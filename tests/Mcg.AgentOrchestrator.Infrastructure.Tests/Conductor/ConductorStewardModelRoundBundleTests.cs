using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorStewardModelRoundBundleTests
{
    [Xunit.Fact]
    public async Task Prompt_contains_bounded_failure_lines_and_tracked_stem_matches()
    {
        using var temp = TempDirectory.Create();
        WorkerProcessRunRequest? request = null;
        var lister = new FixedFiles();
        var round = new ClaudeConductorStewardModelRound(Path.Combine(temp.Path, "receipts"),
            (value, _) =>
            {
                request = value;
                return Task.FromResult(new WorkerProcessRunResult(0, "adjudication", ""));
            }, lister, (_, path) => path is "src/Present.cs" or "AGENTS.md");
        var trigger = Trigger("Stdout plan reason: rejected citation 'src/FooMissing.cs'\n" +
            "Assert.Equal() Failure: Expected: src/Present.cs | Actual: src/FooMissing.cs",
            "files: tests/FooMissingTests.cs, AGENTS.md");

        await round.DispatchAsync(trigger, temp.Path, CancellationToken.None);

        Xunit.Assert.NotNull(request);
        var bundle = Bundle(request!.StandardInput!);
        Xunit.Assert.StartsWith(ConductorStewardEvidenceBundle.Heading, bundle);
        Xunit.Assert.Contains("Stdout plan reason: rejected citation", bundle);
        Xunit.Assert.Contains("Assert.Equal() Failure:", bundle);
        Xunit.Assert.Contains("src/Present.cs: exists", bundle);
        Xunit.Assert.Contains("AGENTS.md: exists", bundle);
        Xunit.Assert.Contains("src/FooMissing.cs: missing", bundle);
        Xunit.Assert.Contains("src/FooMissingVariant.cs", bundle);
        Xunit.Assert.Contains("Candidate commit: candidate-sha", bundle);
        Xunit.Assert.Contains("FooMissing", lister.Stems);
        Xunit.Assert.Equal(temp.Path, lister.Worktree);
    }

    [Xunit.Fact]
    public async Task Bundle_is_capped_even_when_trigger_contains_many_failure_lines()
    {
        using var temp = TempDirectory.Create();
        WorkerProcessRunRequest? request = null;
        var round = new ClaudeConductorStewardModelRound(Path.Combine(temp.Path, "receipts"),
            (value, _) =>
            {
                request = value;
                return Task.FromResult(new WorkerProcessRunResult(0, "adjudication", ""));
            }, new FixedFiles(), (_, _) => true);
        var evidence = string.Join("\n", Enumerable.Repeat("Assertion failure: " + new string('x', 1000), 500));

        await round.DispatchAsync(Trigger(evidence), temp.Path, CancellationToken.None);

        var bundle = Bundle(request!.StandardInput!);
        Xunit.Assert.True(bundle.Length < 4500, $"Bundle length was {bundle.Length}.");
        Xunit.Assert.Contains("[failure lines truncated]", bundle);
    }

    [Xunit.Fact]
    public async Task File_lookup_failure_is_reported_without_aborting_round()
    {
        using var temp = TempDirectory.Create();
        WorkerProcessRunRequest? request = null;
        var round = new ClaudeConductorStewardModelRound(Path.Combine(temp.Path, "receipts"),
            (value, _) =>
            {
                request = value;
                return Task.FromResult(new WorkerProcessRunResult(0, "adjudication", ""));
            }, new ThrowingFiles(), (_, _) => false);

        var output = await round.DispatchAsync(Trigger("Failure in src/FooMissing.cs"),
            temp.Path, CancellationToken.None);

        Xunit.Assert.Equal("adjudication", output);
        Xunit.Assert.Contains("tracked-file lookup failed: IOException", Bundle(request!.StandardInput!));
    }

    [Xunit.Fact]
    public async Task Planner_rejection_keeps_the_five_class_refusal_verbatim()
    {
        using var temp = TempDirectory.Create();
        WorkerProcessRunRequest? request = null;
        var round = new ClaudeConductorStewardModelRound(Path.Combine(temp.Path, "receipts"),
            (value, _) =>
            {
                request = value;
                return Task.FromResult(new WorkerProcessRunResult(0, "adjudication", ""));
            }, new FixedFiles(), (_, _) => false);
        const string refusal = "Planner gate test obligation selectors match no declared test class: " +
            "'AlphaTimelineTests', 'BravoLedgerTests', 'CharlieGateTests', 'DeltaRouteTests', 'EchoBundleTests'. " +
            "Name a declared test class, an exact Class.Method, or a class the current brief creates, then replan.";
        var trigger = Trigger("worker stderr\n[orchestrator Planner output contract rejection]\n" + refusal);

        await round.DispatchAsync(trigger, temp.Path, CancellationToken.None);

        Xunit.Assert.Contains(refusal, Bundle(request!.StandardInput!));
    }

    [Xunit.Fact]
    public void Inline_marker_keeps_the_original_bundle()
    {
        var trigger = Trigger("worker stderr [orchestrator Planner output contract rejection]\nignored");
        var bundle = ConductorStewardEvidenceBundle.Build(trigger, "unused", new FixedFiles(), (_, _) => false);
        Xunit.Assert.Equal(string.Join(Environment.NewLine,
            "## Precomputed evidence bundle", "Candidate commit: candidate-sha", "Failure and rejection lines:",
            "worker stderr [orchestrator Planner output contract rejection]", "Cited repository paths:",
            "none found", "", "## Operator lessons", "none"), bundle);
    }

    [Xunit.Fact]
    public void Marker_free_bundle_retains_original_filter_and_format()
    {
        var trigger = Trigger("ignored |  reason: bad mapping  \nmore noise");
        var bundle = ConductorStewardEvidenceBundle.Build(trigger, "unused", new FixedFiles(), (_, _) => false);
        Xunit.Assert.Equal(string.Join(Environment.NewLine,
            "## Precomputed evidence bundle", "Candidate commit: candidate-sha", "Failure and rejection lines:",
            "reason: bad mapping", "Cited repository paths:", "none found", "", "## Operator lessons", "none"), bundle);
    }

    [Xunit.Fact]
    public void Last_marker_has_independent_bounds_and_retains_spacing()
    {
        const string marker = "[orchestrator Planner output contract rejection]";
        var trigger = Trigger($"{marker}\nstale\n{marker}\r\n  one | two  \r\n" + new string('x', 401));
        var bundle = ConductorStewardEvidenceBundle.Build(trigger, "unused", new FixedFiles(), (_, _) => false);
        Xunit.Assert.DoesNotContain("stale", bundle);
        Xunit.Assert.Contains("Planner rejection reason:" + Environment.NewLine + "  one | two  \r\n" +
            new string('x', 400) + Environment.NewLine + "[failure lines truncated]", bundle);
    }

    [Xunit.Theory]
    [Xunit.InlineData(null, "worker stderr")]
    [Xunit.InlineData("  ", "worker stderr")]
    [Xunit.InlineData("selectors match no declared test class: 'AlphaTests'.", "worker stderr")]
    [Xunit.InlineData("selectors match no declared test class: 'AlphaTests'.",
        "worker stderr\r\n[orchestrator Planner output contract rejection]\r\nselectors match no declared test class: 'AlphaTests'.\r\n")]
    public void Planner_verification_carries_the_rejection_reason_once(string? reason, string stderr)
    {
        using var harness = new StewardHarness("B");
        var now = DateTimeOffset.UtcNow;
        harness.Kernel.RecordTaskDispatch(harness.Goal.Id, harness.Task.Id,
            new Mcg.AgentOrchestrator.Core.TaskDispatchRecord("worker", "test.exe", harness.Root, now, BaseCommit: StewardHarness.Sha));
        harness.Kernel.RecordTaskVerification(harness.Goal.Id, harness.Task.Id,
            new Mcg.AgentOrchestrator.Core.TaskVerificationRecord("test.exe", harness.Root, 1, "", stderr, now,
                WorkerResultPresent: true, OrchestratorFailureReason: reason, CompletionVerdictRule: "planner-output-contract-rejected"));
        harness.Kernel.ReportTaskProgress(harness.Goal.Id, harness.Task.Id, Mcg.AgentOrchestrator.Core.WorkTaskStatus.Failed, "failed");

        var trigger = Xunit.Assert.Single(new ConductorStewardTriggerDetector().Detect(harness.Goal));
        if (string.IsNullOrWhiteSpace(reason))
        {
            Xunit.Assert.Equal(stderr, trigger.Evidence);
            return;
        }
        var expected = stderr == "worker stderr"
            ? $"worker stderr\n[orchestrator Planner output contract rejection]\n{reason}\n"
            : stderr;
        Xunit.Assert.Equal(expected, trigger.Evidence);
        Xunit.Assert.NotNull(new ConductorStewardDeterministicRoute().TryBuild(trigger, "unused"));
    }

    [Xunit.Fact]
    public async Task New_classes_revise_the_brief_before_routing_the_failed_planner()
    {
        using var harness = new StewardHarness("B");
        var (host, _) = SeedRejectedPlanner(harness);
        var original = harness.Goal.AuthoritativeBrief.Text;
        host.ServiceTick(harness.Kernel);
        Xunit.Assert.Equal(original + "\n\nPlanned test classes: AlphaTests — tests/Project/AlphaTests.cs; " +
            "BravoTests — tests/Project/BravoTests.cs.", harness.Goal.AuthoritativeBrief.Text);
        Xunit.Assert.Empty(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));

        host.ServiceTick(harness.Kernel);
        var intent = Xunit.Assert.Single(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        Xunit.Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        Xunit.Assert.Equal(harness.Task.Id.Value, intent.TaskId);
        var payload = System.Text.Json.JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(
            intent.PayloadJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Xunit.Assert.NotNull(payload);
        Xunit.Assert.Equal("ContractClarification", payload.Cause);
        Xunit.Assert.Contains("brief now names", payload.Text);
        Xunit.Assert.Equal(0, harness.Model.Calls);
    }

    [Xunit.Fact]
    public void Refused_terminal_revision_returns_the_original_feedback_for_the_planner()
    {
        using var harness = new StewardHarness("B");
        var (host, trigger) = SeedRejectedPlanner(harness);
        var original = harness.Goal.AuthoritativeBrief.Text;
        harness.Kernel.CancelGoal(harness.Goal.Id, "Cancelled after detection");
        var output = host.ApplyDeterministicRoute(harness.Kernel, trigger, harness.Root);
        Xunit.Assert.Equal(original, harness.Goal.AuthoritativeBrief.Text);
        Xunit.Assert.Contains("brief-revision-refused", File.ReadAllText(harness.ConductPath));
        Xunit.Assert.Equal(new ConductorStewardDeterministicRoute().TryBuild(trigger, harness.Root), output);
        var route = ConductorStewardAdjudicationParser.Parse(output!);
        Xunit.Assert.Equal(harness.Task.Id.Value, route.TargetTaskId);
        Xunit.Assert.Equal("ContractClarification", route.Cause);
        Xunit.Assert.Contains("name the class with its tests/ path", route.Text);
    }

    private static (ConductorStewardHost Host, ConductorStewardTrigger Trigger) SeedRejectedPlanner(StewardHarness harness)
    {
        harness.Kernel.ReviseGoalBrief(harness.Goal.Id, "Add coverage in tests/Project/Conductor/Example.cs");
        var now = DateTimeOffset.UtcNow;
        harness.Kernel.RecordTaskDispatch(harness.Goal.Id, harness.Task.Id,
            new TaskDispatchRecord("worker", "test.exe", harness.Root, now, BaseCommit: StewardHarness.Sha));
        harness.Kernel.RecordTaskVerification(harness.Goal.Id, harness.Task.Id,
            new TaskVerificationRecord("test.exe", harness.Root, 1, "", "worker stderr", now,
                WorkerResultPresent: true, CompletionVerdictRule: "planner-output-contract-rejected",
                OrchestratorFailureReason: "selectors match no declared test class: 'AlphaTests', 'BravoTests', 'AlphaTests'."));
        harness.Kernel.ReportTaskProgress(harness.Goal.Id, harness.Task.Id, WorkTaskStatus.Failed, "failed");
        var detector = new ConductorStewardTriggerDetector();
        var host = new ConductorStewardHost(
            new ConductorStewardTriggerStore(Path.Combine(harness.Root, "revision-triggers.db")),
            detector, harness.Model, harness.Intents, new AdjudicationEvidenceResolver(harness.Root),
            _ => 7, _ => harness.Root, new GoalLifecycleEventWriter(Path.Combine(harness.Root, "lifecycle")),
            new ConductEventLogWriter(harness.ConductPath),
            deterministicRoute: new ConductorStewardDeterministicRoute(new NoMatches()));
        return (host, Xunit.Assert.Single(detector.Detect(harness.Goal)));
    }

    private sealed class NoMatches : IConductorStewardTrackedFileLister
    {
        public IReadOnlyList<string> MatchingFiles(string worktree, string stem) => [];
    }

    private static string Bundle(string prompt)
    {
        var start = prompt.IndexOf(ConductorStewardEvidenceBundle.Heading, StringComparison.Ordinal);
        Xunit.Assert.True(start >= 0);
        var end = prompt.IndexOf("Current refined acceptance criteria:", start, StringComparison.Ordinal);
        Xunit.Assert.True(end > start);
        return prompt[start..end].Trim();
    }

    private static ConductorStewardTrigger Trigger(string evidence, string workerResult = "") => new(
        "goal", "task", "candidate-sha", ConductorStewardTriggerKind.PlannerOutputContractRejected,
        DateTimeOffset.UtcNow, evidence, workerResult, [], ["criterion"]);

    private sealed class FixedFiles : IConductorStewardTrackedFileLister
    {
        internal List<string> Stems { get; } = [];
        internal string? Worktree { get; private set; }
        public IReadOnlyList<string> MatchingFiles(string worktree, string stem)
        {
            Worktree = worktree;
            Stems.Add(stem);
            return ["src/FooMissingVariant.cs", "tests/FooMissingTests.cs"];
        }
    }

    private sealed class ThrowingFiles : IConductorStewardTrackedFileLister
    {
        public IReadOnlyList<string> MatchingFiles(string worktree, string stem) =>
            throw new IOException("git unavailable");
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path) => Path = path;
        internal string Path { get; }
        internal static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "mcg-steward-bundle-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
