using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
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

    private const string Metric = "routine-gate-git-launches";

    private Task<string> Define(int? windowSize = null, EpicOutcomeBaseline? baseline = null)
        => Define(Definition(windowSize, baseline));

    private async Task<string> Define(EpicOutcomeDefinition definition)
    {
        Directory.CreateDirectory(root);
        var epic = await new PortfolioStore(Portfolio).AddEpicAsync("Cost", description: "Verification costs");
        await new EpicPlanStore(Portfolio).DefineOutcomeAsync(epic.Id, definition, "define",
            new("owner", OperatorActorKind.Human, "cli", AuthorizationTier.Mutate));
        return epic.Id;
    }

    private static EpicOutcomeDefinition Definition(int? windowSize, EpicOutcomeBaseline? baseline = null)
    {
        var definition = new EpicOutcomeDefinition(1, 0, "Control launches",
            [new("git", "Git launches", "file-sha256", "gate", new("full-run-git-launches", 100)),
             new("manual", "Manual check", "file-sha256", "operator")]);
        if (windowSize is not null)
            definition = definition with { Requirements = [.. definition.Requirements,
                new("routine", "Routine Git launches", "file-sha256", "gate", new(Metric, 100, windowSize, baseline))] };
        return definition;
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

    [Fact]
    public async Task Routine_definition_validation_and_legacy_load()
    {
        var options = EpicOutcomeContract.JsonOptions;
        var legacy = JsonSerializer.Deserialize<EpicOutcomeGateEvidence>(
            """{"metricName":"full-run-git-launches","maximum":100}""", options)!;
        Assert.Null(legacy.WindowSize);
        Assert.DoesNotContain("windowSize", JsonSerializer.Serialize(legacy, options));
        EpicOutcomeDefinition Definition(EpicOutcomeGateEvidence gate) =>
            new(1, 0, "Cost", [new("git", "Git launches", "file-sha256", "gate", gate)]);
        EpicOutcomeContract.Validate(Definition(legacy));
        var routine = new EpicOutcomeGateEvidence(Metric, 100, 3);
        EpicOutcomeContract.Validate(Definition(routine));
        foreach (var invalid in new[] { routine with { WindowSize = null }, routine with { WindowSize = 0 },
            routine with { WindowSize = -1 }, routine with { Maximum = 0 }, legacy with { WindowSize = 3 } })
            Assert.Equal("outcome-requirement-invalid",
                Assert.Throws<ArgumentException>(() => EpicOutcomeContract.Validate(Definition(invalid))).Message);

        var history = await History(await Define(3));
        Assert.Equal(routine, Assert.Single(history.Current!.Requirements, item => item.Id == "routine").GateEvidence);
    }

    private EpicOutcomeBaseline SampleBaseline() =>
        new(12.5m, 2, start, start.AddMinutes(1), ["old-a", "old-b"], start.AddMinutes(2));

    private static void AssertBaseline(EpicOutcomeBaseline expected, EpicOutcomeBaseline? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Value, actual.Value);
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.FirstStartedAt, actual.FirstStartedAt);
        Assert.Equal(expected.LastStartedAt, actual.LastStartedAt);
        Assert.Equal(expected.SourceAttemptIds.ToArray(), actual.SourceAttemptIds.ToArray());
        Assert.Equal(expected.ComputedAt, actual.ComputedAt);
    }

    [Fact]
    public async Task Routine_baseline_round_trips_and_validation_rejects_inconsistent_baselines()
    {
        var baseline = SampleBaseline();
        var history = await History(await Define(2, baseline));
        AssertBaseline(baseline, history.Current!.Requirements.Single(r => r.Id == "routine").GateEvidence!.Baseline);
        var legacy = Definition(2);
        EpicOutcomeContract.Validate(legacy);
        Assert.DoesNotContain("baseline", JsonSerializer.Serialize(legacy, EpicOutcomeContract.JsonOptions));

        foreach (var invalid in new[]
        {
            baseline with { Count = 1, SourceAttemptIds = ["a"] },
            baseline with { SourceAttemptIds = ["a"] },
            baseline with { SourceAttemptIds = ["a", "a"] },
            baseline with { Value = -1 },
            baseline with { FirstStartedAt = start.AddMinutes(2) }
        })
            Assert.Equal("outcome-requirement-invalid",
                Assert.Throws<ArgumentException>(() => EpicOutcomeContract.Validate(Definition(2, invalid))).Message);
    }

    [Fact]
    public async Task Define_time_baseline_uses_newest_window_before_instant_keeps_supplied_and_warns_when_short()
    {
        Gate(0, 110);
        Gate(1, 32);
        Gate(2, 11);
        Gate(3, null);
        Gate(4, 80);
        Gate(5, 90);
        var instant = start.AddMinutes(4);
        var supplied = SampleBaseline();
        var definition = Definition(2);
        definition = definition with { Requirements = [.. definition.Requirements,
            new("supplied", "Saved", "file-sha256", "gate", new(Metric, 100, 2, supplied)),
            new("short", "Long window", "file-sha256", "gate", new(Metric, 100, 4))] };
        var warnings = new List<string>();
        var filled = RoutineBaselineWindow.Fill(definition, root, null, instant, warnings.Add);
        Assert.Same(supplied, filled.Requirements.Single(r => r.Id == "supplied").GateEvidence!.Baseline);
        Assert.Null(filled.Requirements.Single(r => r.Id == "short").GateEvidence!.Baseline);
        Assert.Contains("requirement=short", Assert.Single(warnings));
        var saved = (await History(await Define(filled))).Current!;
        AssertBaseline(new(21.5m, 2, start.AddMinutes(1), start.AddMinutes(2),
            ["solo/goal/gate-1", "solo/goal/gate-2"], instant),
            saved.Requirements.Single(r => r.Id == "routine").GateEvidence!.Baseline);
        AssertBaseline(supplied, saved.Requirements.Single(r => r.Id == "supplied").GateEvidence!.Baseline);
        Assert.Null(saved.Requirements.Single(r => r.Id == "short").GateEvidence!.Baseline);
    }

    [Fact]
    public async Task Baseline_skips_non_gate_requirements_and_rejects_full_run_baseline()
    {
        Gate(0, 42);
        var definition = RoutineBaselineWindow.Fill(Definition(null), root, null, start.AddMinutes(1), message => Assert.Fail(message));
        Assert.Null(definition.Requirements.Single(r => r.Id == "manual").GateEvidence);
        var full = definition.Requirements.Single(r => r.Id == "git");
        Assert.Null(full.GateEvidence!.Baseline);
        var epic = await Define(definition);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(2));
        Assert.Empty((await History(epic)).Observations);
        var invalid = full with { GateEvidence = full.GateEvidence with { Baseline = SampleBaseline() } };
        Assert.Equal("outcome-requirement-invalid", Assert.Throws<ArgumentException>(() =>
            EpicOutcomeContract.Validate(definition with { Requirements = [invalid] })).Message);
    }

    [Fact]
    public async Task Routine_define_replays_the_original_payload_after_rotation_and_rejects_changed_inputs()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var epic = await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("Cost");
        var past = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Gate(0, 20, workspace.OrchestratorDirectory, past);
        Gate(1, 40, workspace.OrchestratorDirectory, past);
        var path = Path.Combine(root, "definition.json");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        void Submit(EpicOutcomeDefinition definition)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(definition, EpicOutcomeContract.JsonOptions));
            CliEpicOutcomeCommands.Submit(["epic-outcome-define", epic.Id, "--text-file", path,
                "--operator-actor", "owner", "--idempotency-key", "routine-replay", "--json"], workspace);
        }

        var original = Definition(2);
        Submit(original);
        var first = await intents.GetByIdempotencyKeyAsync("routine-replay");
        Assert.NotNull(first);
        var payload = JsonSerializer.Deserialize<EpicOutcomeDefineOperatorIntentPayload>(first.PayloadJson, EpicOutcomeContract.JsonOptions)!;
        var baseline = payload.Definition.Requirements.Single(r => r.Id == "routine").GateEvidence!.Baseline;
        Assert.NotNull(baseline);
        Assert.Equal(30m, baseline.Value);
        Assert.Equal(first.CreatedAt, baseline.ComputedAt);

        Directory.Delete(Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"), recursive: true);
        Submit(original);
        var replay = await intents.GetByIdempotencyKeyAsync("routine-replay");
        Assert.Equal(first.Id, replay!.Id);
        Assert.Equal(first.PayloadJson, replay.PayloadJson);
        Assert.Throws<InvalidOperationException>(() => Submit(original with { DisplayText = "Changed" }));
        Assert.Throws<InvalidOperationException>(() => Submit(Definition(2, baseline with { Value = 31m })));
    }

    private string Gate(int minute, int? git, string? orchestratorDirectory = null, DateTimeOffset? origin = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(orchestratorDirectory ?? root, "acceptance-gate-attempts", "goal"));
        var id = FormattableString.Invariant($"gate-{minute}");
        var prefix = Path.Combine(directory.FullName, id);
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new
        {
            attemptId = id, startedAt = (origin ?? start).AddMinutes(minute), kind = "gate"
        }));
        File.WriteAllText(prefix + ".out.log",
            "PHASE_PROGRESS goal=goal phase=gate-phase-breakdown target=scope=verifier-run;outcome=completed;total_ms=300000;longest_lane_ms=200000");
        var path = prefix + ".lane-0.launch-lock-summary.txt";
        File.WriteAllText(path, "LAUNCH_LOCK_SUMMARY pid=42 launches=120\n");
        if (git is not null)
            File.AppendAllText(path, FormattableString.Invariant(
                $"LAUNCH_LOCK_BY_IMAGE pid=42 class=a git={git} powershell=0 pwsh=0 icacls=0 cmd=0 dotnet=0 other=0"));
        return path;
    }

    [Fact]
    public async Task Routine_window_at_maximum_then_over_records_met_then_unmet()
    {
        var epic = await Define(3);
        await RecordTwoWindows(epic, null);
    }

    [Fact]
    public async Task Saved_baseline_is_copied_into_receipts_after_baseline_sources_are_deleted()
    {
        Gate(-3, 10);
        Gate(-2, 15);
        Gate(-1, 20);
        var definition = RoutineBaselineWindow.Fill(Definition(3), root, null, start, message => Assert.Fail(message));
        var epic = await Define(definition);
        var saved = (await History(epic)).Current!.Requirements.Single(r => r.Id == "routine").GateEvidence!.Baseline;
        Assert.NotNull(saved);
        Directory.Delete(Path.Combine(root, "acceptance-gate-attempts", "goal"), recursive: true);
        await RecordTwoWindows(epic, saved);
    }

    private async Task RecordTwoWindows(string epic, EpicOutcomeBaseline? baseline)
    {
        Gate(0, 1);
        Gate(1, 120);
        Gate(2, 90);
        Gate(3, 100);
        await Recorder.RecordRoutineWindowsAsync(start.AddHours(1));
        var first = Assert.Single((await History(epic)).Observations);
        Assert.True(first.Met);
        AssertWindow(first, 100, 1, baseline);

        Gate(4, 101);
        Gate(5, 95);
        Gate(6, 120);
        await Recorder.RecordRoutineWindowsAsync(start.AddHours(2));
        var history = await History(epic);
        Assert.Equal(2, history.Observations.Count);
        var second = Assert.Single(history.Observations, item => item.Sequence == 2);
        Assert.False(second.Met);
        Assert.Equal(first.ReceiptId, Assert.Single(second.SupersedesReceiptIds));
        AssertWindow(second, 101, 4, baseline);
    }

    private void AssertWindow(EpicOutcomeObservation observation, decimal expected, int first, EpicOutcomeBaseline? baseline = null)
    {
        Assert.Equal(Folder, Path.GetDirectoryName(observation.Source.Locator));
        var bytes = File.ReadAllBytes(observation.Source.Locator);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), observation.Source.Sha256);
        using var receipt = JsonDocument.Parse(bytes);
        var json = receipt.RootElement;
        Assert.Equal(Metric, json.GetProperty("metric").GetString());
        var stored = json.GetProperty("baseline");
        if (baseline is null)
            Assert.Equal(JsonValueKind.Null, stored.ValueKind);
        else
            AssertBaseline(baseline, stored.Deserialize<EpicOutcomeBaseline>(EpicOutcomeContract.JsonOptions));
        Assert.Equal(expected, json.GetProperty("value").GetDecimal());
        Assert.Equal(100m, json.GetProperty("maximum").GetDecimal());
        Assert.Equal(observation.Met, json.GetProperty("met").GetBoolean());
        var window = json.GetProperty("window");
        Assert.Equal("routine-gates", window.GetProperty("kind").GetString());
        Assert.Equal(3, window.GetProperty("count").GetInt32());
        Assert.Equal(start.AddMinutes(first), window.GetProperty("firstStartedAt").GetDateTimeOffset());
        Assert.Equal(start.AddMinutes(first + 2), window.GetProperty("lastStartedAt").GetDateTimeOffset());
        Assert.Equal(Enumerable.Range(first, 3).Select(i => FormattableString.Invariant($"solo/goal/gate-{i}")),
            json.GetProperty("sourceAttemptIds").EnumerateArray().Select(id => id.GetString()));
    }

    [Fact]
    public async Task Routine_short_window_records_nothing_and_repeat_records_once()
    {
        var epic = await Define(2);
        Gate(1, 0);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(2));
        Assert.Empty((await History(epic)).Observations);
        Gate(2, null);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(3));
        Assert.Empty((await History(epic)).Observations);
        Assert.False(Directory.Exists(Folder));
        Gate(3, 101);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(4));
        var original = Assert.Single((await History(epic)).Observations);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(5));
        Assert.Equal(original.ReceiptId, Assert.Single((await History(epic)).Observations).ReceiptId);
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(Assert.Single(Directory.GetFiles(Folder))));
        Assert.Equal(50.5m, receipt.RootElement.GetProperty("value").GetDecimal());
    }

    [Fact]
    public async Task Routine_path_skips_undeclared_and_evaluator_reports_state()
    {
        var epic = await Define(1);
        await Recorder.RecordAsync(First, [Summary(First, 0, 60)], start);
        Assert.Equal("git", Assert.Single((await History(epic)).Observations).RequirementId);
        Gate(1, 101);
        await Recorder.RecordRoutineWindowsAsync(start.AddMinutes(2));
        var history = await History(epic);
        Assert.DoesNotContain(history.Observations, item => item.RequirementId == "manual");
        Assert.Single(history.Observations, item => item.RequirementId == "git");
        var recorded = Assert.Single(history.Observations, item => item.RequirementId == "routine");
        var projection = EpicOutcomeEvaluator.Evaluate(history, EpicOutcomeReceipts.Problem);
        var routine = Assert.Single(projection.Requirements, item => item.Id == "routine");
        Assert.Equal(EpicOutcomeState.Unmet, routine.State);
        Assert.Equal(recorded.ReceiptId, Assert.Single(routine.ReceiptIds));
    }

    [Fact]
    public async Task Coordinator_poll_records_routine_window_without_early_summary_reads()
    {
        var epic = await Define(2);
        var path = Path.Combine(root, "events.db");
        _ = new SqliteRunEventStore(path);
        using var coordinator = new MainFullVerificationCoordinator(new MainFullVerificationStore(path),
            CollaborationItemStore.ForDirectory(root), 21600, () => null, (_, _) => null,
            () => start.AddHours(1), progress.Add, gateEvidence: Recorder);
        var summary = Gate(1, 100);
        using (File.Open(summary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            coordinator.Poll();
            Assert.Empty(progress);
            Assert.Empty((await History(epic)).Observations);
            Gate(2, 100);
            coordinator.Poll();
            Assert.Contains(progress, line => line.Contains(summary, StringComparison.Ordinal));
            Assert.Empty((await History(epic)).Observations);
        }
        coordinator.Poll();
        Assert.Single((await History(epic)).Observations);
        progress.Clear();
        using (File.Open(Gate(3, 100), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            coordinator.Poll();
            Assert.Empty(progress);
        }
        Gate(4, 100);
        coordinator.Poll();
        Assert.Equal(2, (await History(epic)).Observations.Count);

        progress.Clear();
        Gate(5, 100);
        File.WriteAllText(Path.Combine(root, "acceptance-gate-attempts", "goal", "gate-5.attempt.json"), "{");
        coordinator.Poll();
        var failure = Assert.Single(progress);
        Assert.Contains("result=failed", failure);
        Assert.DoesNotContain("\r", failure);
        Assert.DoesNotContain("\n", failure);
        Gate(5, 100);
        Gate(6, 100);
        coordinator.Poll();
        Assert.Equal(3, (await History(epic)).Observations.Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
