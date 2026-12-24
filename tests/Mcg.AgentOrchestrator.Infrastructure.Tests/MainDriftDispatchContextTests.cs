using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static ConductorDriverSharedHelpers;

// Parallel-safe. Each test owns its kernel, repository, worktree and receipt store.
public sealed class MainDriftDispatchContextTests
{
    private const string MainBranch = "main";
    private const string FirstSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SecondSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void OverlapNote_RendersEveryRecordGroupedByCommitInStableOrder()
    {
        MainDriftSymbolOverlap[] overlaps =
        [
            new("a", "goal-a", SecondSha, "main-a"),
            new("b", "goal-b", FirstSha, "main-a"),
            new("a", "goal-b", FirstSha, "main-a"),
            new("a", "goal-a", FirstSha, "main-b"),
            new("a", "goal-a", FirstSha, "main-a"),
            new("a", "goal-a", FirstSha, "main-a"),
            new("a", "goal-c\r\nDispatched main: " + SecondSha, SecondSha, "dir\\main\t\u0001\u2028 ")
        ];

        Assert.Equal(new[]
        {
            "Main drift overlaps:",
            $"Main commit {FirstSha}",
            $"Overlap main commit {FirstSha}: identifier a, goal path goal-a, main path main-a",
            $"Overlap main commit {FirstSha}: identifier a, goal path goal-a, main path main-a",
            $"Overlap main commit {FirstSha}: identifier a, goal path goal-a, main path main-b",
            $"Overlap main commit {FirstSha}: identifier a, goal path goal-b, main path main-a",
            $"Overlap main commit {FirstSha}: identifier b, goal path goal-b, main path main-a",
            $"Main commit {SecondSha}",
            $"Overlap main commit {SecondSha}: identifier a, goal path goal-a, main path main-a",
            $"Overlap main commit {SecondSha}: identifier a, goal path goal-c\\r\\nDispatched main: {SecondSha}, " +
                "main path dir\\\\main\\t\\u0001\\u2028\\u0020"
        }, MainDriftOverlapNote.Render(Receipt(overlaps)).Split('\n'));
    }

    [Fact]
    public void OverlapNote_TruncatesManyOverlapsWithOmittedCountUnderCeiling()
    {
        const int limit = 40;
        var overlaps = Enumerable.Range(0, limit + 7).Reverse()
            .Select(index => new MainDriftSymbolOverlap($"id{index:D2}", "goal", FirstSha, "main")).ToArray();
        var expectedRecords = Enumerable.Range(0, limit)
            .Select(index => $"Overlap main commit {FirstSha}: identifier id{index:D2}, goal path goal, main path main")
            .ToArray();

        var truncated = MainDriftOverlapNote.Render(Receipt(overlaps));
        Assert.InRange(truncated.Length, 1, 6000);
        var lines = truncated.Split('\n');
        Assert.Equal(expectedRecords, lines[2..^1]);
        Assert.Equal("Omitted 7 more overlap records.", lines[^1]);

        var atLimit = MainDriftOverlapNote.Render(Receipt(overlaps[7..]));
        Assert.Equal(expectedRecords, atLimit.Split('\n')[2..]);

        var oversized = new MainDriftSymbolOverlap("oversized", new string('x', 6000), FirstSha, "main");
        var bounded = MainDriftOverlapNote.Render(Receipt([oversized, overlaps[^1]]));
        Assert.Equal(new[] { "Main drift overlaps:", $"Main commit {FirstSha}", expectedRecords[0],
            "Omitted 1 more overlap records." }, bounded.Split('\n'));
    }

    [Fact]
    public void OverlapNote_EmptyReceiptRendersNothing() => Assert.Empty(MainDriftOverlapNote.Render(Receipt([])));

    [Fact]
    public void DispatchedMainNote_RoundTripsAndRejectsMalformedLines()
    {
        var marker = MainDriftOverlapNote.RenderDispatchedMain(FirstSha.ToUpperInvariant());
        Assert.Equal($"Dispatched main: {FirstSha}", marker);
        Assert.True(MainDriftOverlapNote.TryReadDispatchedMain(marker, out var sha));
        Assert.Equal(FirstSha, sha);
        Assert.True(MainDriftOverlapNote.TryReadDispatchedMain($"Dispatched main: {FirstSha.ToUpperInvariant()}", out sha));
        Assert.Equal(FirstSha, sha);

        foreach (var malformed in new[] { $" {marker}", marker + " ", marker + "\n", marker + "\nreason",
            "context\n" + marker, $"Dispatched main:{FirstSha}", $"Dispatched main:  {FirstSha}", marker[..^1],
            marker + "b", marker[..^1] + "g" })
            Assert.False(MainDriftOverlapNote.TryReadDispatchedMain(malformed, out _));
    }

    [Fact]
    public void IntegratedDispatch_RecordsOverlapNoteAndDispatchedMain()
    {
        var (notes, builds, main) = DispatchWithReceipt(hasOverlap: true, storeReceipt: receipt => receipt);

        Assert.Equal(1, builds);
        var overlap = Assert.Single(notes, note => note.StartsWith("Main drift overlaps:", StringComparison.Ordinal));
        Assert.Contains($"Overlap main commit {main}: identifier Finding, goal path src/Original.cs, main path src/Caller.cs",
            overlap, StringComparison.Ordinal);
        var marker = Assert.Single(notes, note => note.StartsWith("Dispatched main:", StringComparison.Ordinal));
        Assert.True(Array.IndexOf(notes, overlap) < Array.IndexOf(notes, marker));
    }

    [Fact]
    public void NoOverlapReceipt_RecordsNoOverlapNoteAndRunsNoBuildOrRetry()
    {
        var (notes, builds, _) = DispatchWithReceipt(hasOverlap: false, storeReceipt: receipt => receipt);

        Assert.Equal(0, builds);
        Assert.DoesNotContain(notes, note => note.StartsWith("Main drift overlaps:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntegratedDispatch_MissingOrStaleReceiptStillRecordsMarker(bool stale)
    {
        var (notes, builds, _) = DispatchWithReceipt(hasOverlap: true,
            storeReceipt: receipt => stale ? receipt with { GoalRevision = receipt.MergeBase } : null);

        Assert.Equal(0, builds);
        Assert.DoesNotContain(notes, note => note.StartsWith("Main drift overlaps:", StringComparison.Ordinal));
    }

    [Fact]
    public void RecordDispatchContext_InvalidIntegratedMainSha_DoesNotRecordMarker()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Change the helper", [new(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        Assert.Equal(WorkTaskStatus.Assigned, Assert.Single(goal.Tasks).Status);
        var result = new DeveloperBranchIntegrationResult(DeveloperBranchIntegrationStatus.Integrated,
            "fixture integrated result", [], IntegratedMainSha: "abc123");
        var notes = new List<string>();

        MainDriftDeveloperRoute.RecordDispatchContext(goal, (null, null, null), result, (_, _, note) => notes.Add(note));

        Assert.Empty(notes);
    }

    [Fact]
    public void CompletionHeadMissingDispatchedMain_RetriesDeveloperNamingSha()
    {
        using var fixture = new CompletionFixture();
        fixture.RecordNote($"Dispatched main: {fixture.Git.MainHead}");
        fixture.RecordNote("Main not integrated: stale reason from the previous dispatch");
        fixture.RecordNote($"Dispatched main: {fixture.Git.MainHead}");
        fixture.RecordNote("Main not integrated:   ");
        var candidate = fixture.Git.OriginalHead;
        Assert.Equal(1, InfrastructureTestSupport.RunGitProbe(fixture.Git.Worktree,
            ["merge-base", "--is-ancestor", fixture.Git.MainHead, candidate]).ExitCode);
        fixture.MergeMain();

        fixture.Advance(candidate);

        var retry = Assert.Single(fixture.Retries);
        Assert.Equal(fixture.Developer.Id, retry.Task);
        Assert.Equal(RetryRoundKind.Mechanical, retry.Round);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains(fixture.Git.MainHead, retry.Message, StringComparison.Ordinal);
        Assert.Equal(retry.Message, Assert.Single(fixture.PreflightNotes));
        Assert.Equal(0, fixture.StructuralCalls);
        Assert.Equal([AgentRole.Developer], fixture.DispatchedRoles);
    }

    [Theory]
    [InlineData("contains-main", "dispatched-main check passed:")]
    [InlineData("main-not-integrated-after-dispatch", "dispatched-main check exempted:")]
    [InlineData("main-not-integrated-task-note", "dispatched-main check exempted:")]
    [InlineData("no-marker", "dispatched-main check skipped: no dispatched main recorded")]
    [InlineData("malformed-marker", "dispatched-main check skipped: newest dispatched main note is malformed")]
    [InlineData("unreadable-ancestry", "dispatched-main check skipped: git ancestry unavailable")]
    public void CompletionCheck_DoesNotRetry(string scenario, string diagnostic)
    {
        using var fixture = new CompletionFixture();
        var candidate = fixture.Git.OriginalHead;
        if (scenario != "no-marker")
            fixture.RecordNote($"Dispatched main: {(scenario == "unreadable-ancestry" ? SecondSha : fixture.Git.MainHead)}");
        if (scenario == "contains-main") candidate = fixture.MergeMain();
        if (scenario == "malformed-marker") fixture.RecordNote("Dispatched main: invalid");
        if (scenario == "main-not-integrated-after-dispatch") fixture.RecordException("Main not integrated: upstream revert pending");
        if (scenario == "main-not-integrated-task-note") fixture.RecordNote("Main not integrated: upstream revert pending");

        fixture.Advance(candidate);

        Assert.Empty(fixture.Retries);
        Assert.Equal(1, fixture.StructuralCalls);
        Assert.Equal([AgentRole.Tester], fixture.DispatchedRoles);
        var note = Assert.Single(fixture.PreflightNotes);
        Assert.StartsWith("developer-completion structural pre-check passed:", note, StringComparison.Ordinal);
        Assert.Contains("\n" + diagnostic, note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("git stdout read failed: pipe closed", false)]
    [InlineData("I/O failed after process start", false)]
    public void CheckDispatchedMain_ExitOne_RequiresRetryOnlyWithCleanResult(string error, bool requiresRetry)
    {
        var (kernel, goal) = SoftwareGoal("Developer completion main ancestry");
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        kernel.RecordTaskNote(goal.Id, developer.Id, $"Dispatched main: {FirstSha}");

        var result = MainDriftDeveloperRoute.CheckDispatchedMain(goal, developer.Id, "fixture", SecondSha,
            (worktree, args) =>
            {
                Assert.Equal("fixture", worktree);
                Assert.Equal(new[] { "merge-base", "--is-ancestor", FirstSha, SecondSha }, args);
                return new(1, "", error);
            });

        Assert.Equal(requiresRetry, result.RequiresRetry);
        if (requiresRetry)
            Assert.Contains($"does not contain dispatched main {FirstSha}", result.Diagnostic, StringComparison.Ordinal);
        else
            Assert.Equal($"dispatched-main check skipped: git ancestry unavailable for {FirstSha} (exit 1)", result.Diagnostic);
    }

    private static MainDriftReceipt Receipt(IReadOnlyList<MainDriftSymbolOverlap> overlaps) =>
        new(GoalId.New(), SecondSha, FirstSha, FirstSha, [], [], overlaps);

    private static (string[] Notes, int Builds, string Main) DispatchWithReceipt(bool hasOverlap,
        Func<MainDriftReceipt, MainDriftReceipt?> storeReceipt)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Change the helper", [new(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var developer = Assert.Single(goal.Tasks);
        const string original = "class Original\n{\n    internal static int Finding(int value) => 1;\n}\n";
        const string noCall = "class Caller { }\n";
        using var git = new AdditiveConflictGitFixture([
            new("src/Original.cs", original, original, original.Replace("int value", "long value", StringComparison.Ordinal)),
            new("src/Caller.cs", noCall, hasOverlap ? "class Caller { int Run() => Original.Finding(1); }\n"
                : "class Caller { int Run() => 1; }\n", noCall)
        ], goal.Id);
        var receipt = new MainDriftScanner().Scan(goal.Id, git.Worktree, git.MainHead, git.OriginalHead);
        Assert.False(receipt.HasDrift);
        if (hasOverlap)
            Assert.Equal(new MainDriftSymbolOverlap("Finding", "src/Original.cs", git.MainHead, "src/Caller.cs"), Assert.Single(receipt.Overlaps));
        else
            Assert.Empty(receipt.Overlaps);

        var store = new MainDriftReceiptStore(Path.Combine(git.Repository, ".orchestrator"));
        var stored = storeReceipt(receipt);
        if (stored is not null) store.Write(stored);
        var builds = 0;
        var notesAtStart = new List<string[]>();
        var driver = new ConductorDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningPaidWorkerCount: () => 0,
            createWorkspace: _ => throw new InvalidOperationException("Unexpected workspace creation."),
            dispatchAndStart: candidate =>
            {
                notesAtStart.Add(candidate.Timeline.Where(entry => entry.TaskId == developer.Id &&
                    entry.Kind == ProgressKind.TaskNote).Select(entry => entry.Message).ToArray());
                return DispatchStartOutcome.Started();
            },
            startRecordedDispatches: null,
            buildServerShutdown: null,
            runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected acceptance verification."),
            runAdvisorySemanticAcceptance: null,
            retryTask: null,
            recordTaskNote: (goalId, taskId, note) => kernel.RecordTaskNote(goalId, taskId, note),
            recordCriterionRetryFeedback: null,
            clearCriterionRetryFeedback: null,
            rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected landing rebase."),
            land: (_, _) => throw new InvalidOperationException("Unexpected landing."),
            afterSuccessfulLanding: null,
            record: _ => throw new InvalidOperationException("Unexpected goal recording."),
            cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
            writeEscalation: (_, _, reason) => throw new InvalidOperationException($"Unexpected escalation: {reason}"),
            classifyChangeRisk: _ => null,
            integrateMainBeforeDeveloperDispatch: candidate =>
                ConductorDriver.IntegrateMainBeforeDispatch(git.Repository, candidate, AgentRole.Developer, MainBranch));
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, kernel, store, git.Repository, MainBranch,
            new(git.Repository, build: (_, _, _) => { builds++; return new(true, 0, ""); }));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);

        var notes = Assert.Single(notesAtStart);
        Assert.Equal($"Dispatched main: {git.MainHead}", Assert.Single(notes, note => note.StartsWith("Dispatched main:", StringComparison.Ordinal)));
        Assert.Equal(0, InfrastructureTestSupport.RunGitProbe(git.Worktree,
            ["merge-base", "--is-ancestor", git.MainHead, "HEAD"]).ExitCode);
        Assert.DoesNotContain(goal.Timeline, entry => entry.TaskId == developer.Id && entry.Kind == ProgressKind.TaskRetried);
        Assert.Equal(RetryCause.Unknown, developer.PendingRetryCause);
        return (notes, builds, git.MainHead);
    }

    private sealed class CompletionFixture : IDisposable
    {
        private readonly AgentOrchestratorKernel kernel;
        private readonly Goal goal;
        internal AdditiveConflictGitFixture Git { get; }
        internal TaskSpec Developer { get; }
        internal List<(TaskId Task, string Message, RetryRoundKind? Round, RetryCause Cause)> Retries { get; } = [];
        internal List<string> PreflightNotes { get; } = [];
        internal List<AgentRole> DispatchedRoles { get; } = [];
        internal int StructuralCalls { get; private set; }

        internal CompletionFixture()
        {
            (kernel, goal) = SoftwareGoal("Developer completion main ancestry");
            Developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            foreach (var task in goal.Tasks.TakeWhile(task => task.RequiredRole != AgentRole.Tester))
                PassVerification(kernel, goal, task);
            Git = new([
                new("src/Goal.cs", "class Goal { }\n", "class Goal { }\n", "class Goal { int Value; }\n"),
                new("src/Trunk.cs", "class Trunk { }\n", "class Trunk { int Value; }\n", "class Trunk { }\n")
            ], goal.Id);
        }

        internal void RecordNote(string note) => kernel.RecordTaskNote(goal.Id, Developer.Id, note);
        internal void RecordException(string note) => kernel.RecordOperatorTaskNote(goal.Id, Developer.Id, note);

        internal string MergeMain()
        {
            AdditiveConflictGitFixture.Git(Git.Worktree, "merge", "--no-edit", MainBranch);
            return AdditiveConflictGitFixture.Git(Git.Worktree, "rev-parse", "HEAD").Trim();
        }

        internal void Advance(string candidateSha)
        {
            var driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: candidate =>
                {
                    DispatchedRoles.Add(candidate.Tasks.First(task => task.Status == WorkTaskStatus.Assigned).RequiredRole);
                    return DispatchStartOutcome.Started();
                },
                retryTaskWithCause: (goalId, taskId, message, kind, cause) =>
                {
                    Retries.Add((taskId, message, kind, cause));
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: kind, retryCause: cause);
                },
                recordTaskNote: (_, taskId, note) =>
                {
                    Assert.Equal(Developer.Id, taskId);
                    PreflightNotes.Add(note);
                    RecordNote(note);
                },
                executionDirectory: Git.Repository,
                getPreReviewEvidenceContext: _ => new(candidateSha, [], null, "fixture", true, false));
            driver.OverrideTestFirstScopeReaderForTests((_, _, _) => TestFirstScopeResult.Skip("fixture"));
            driver.OverrideDeveloperCompletionStructuralPreflightForTests(_ =>
            {
                StructuralCalls++;
                return new(false, "fixture structural check complete");
            }, TimeSpan.FromSeconds(30));

            Assert.IsType<ConductorAdvanceOutcome.Executed>(driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative).Outcome);
        }

        public void Dispose() => Git.Dispose();
    }
}
