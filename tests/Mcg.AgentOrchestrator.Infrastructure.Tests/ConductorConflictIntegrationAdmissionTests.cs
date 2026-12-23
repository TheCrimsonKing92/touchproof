using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorConflictIntegrationRecordTests;

// Parallel-safe: all git state and kernel state belong to each fixture.
public sealed class ConductorConflictIntegrationAdmissionTests
{
    [Fact]
    public void Dispatch_MatchingRound_StartsDiff3MergeAndAdmitsIdempotently()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var git = fixture.GitFixture;
        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
        Assert.Equal(git.OriginalHead, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(WidgetPath, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U").Trim());
        Assert.Contains("<<<<<<< ", git.Read());
        Assert.Contains("||||||| ", git.Read());
        Assert.Contains("=======", git.Read());
        Assert.Contains(">>>>>>> ", git.Read());
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
        var calls = fixture.InnerCalls;
        // Recovery after a crash between merge and marker must also be idempotent.
        ConductorConflictIntegrationMarker.Remove(git.Worktree);
        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(git.OriginalHead, result.OriginalCandidateSha);
        Assert.Equal(git.MainHead, result.IntegratedMainSha);
        Assert.Equal(calls, fixture.InnerCalls);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
    }

    [Fact]
    public void Dispatch_AssignedDeveloper_RecordsAndAdmitsQueuedRound()
    {
        using var fixture = new Fixture();
        var git = fixture.GitFixture;
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
            RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        var retryAt = fixture.Developer.LatestRetryAt;
        var retryCause = fixture.Developer.PendingRetryCause;
        var retryFeedback = fixture.Developer.AcceptedRetryFeedback;
        Assert.NotNull(retryAt);
        var timelineCountBeforeIntegration = fixture.Goal.Timeline.Count;

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(1, fixture.InnerCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        using var journal = JsonDocument.Parse(fixture.Entry.Detail!);
        var round = journal.RootElement;
        Assert.Equal(fixture.Developer.Id.Value, round.GetProperty("DeveloperTaskId").GetString());
        Assert.Equal(git.OriginalHead, round.GetProperty("OriginalHead").GetString());
        Assert.Equal(git.MainHead, round.GetProperty("MainSha").GetString());
        Assert.True(round.GetProperty("Admitted").GetBoolean());
        Assert.Equal(retryAt, round.GetProperty("RetryAt").Deserialize<DateTimeOffset?>());
        Assert.Equal(new[] { WidgetPath }, fixture.InnerResult!.ConflictPaths);
        Assert.Equal(fixture.InnerResult.ConflictPaths, round.GetProperty("ConflictPaths").Deserialize<string[]>());
        Assert.Equal(new[] { WidgetPath }, result.ConflictPaths);
        Assert.Empty(result.ApprovedAdditionalPaths);
        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
        Assert.Equal(git.OriginalHead, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(WidgetPath, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U").Trim());
        Assert.Contains("||||||| ", git.Read());
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));

        ConductorConflictIntegrationMarker.Remove(git.Worktree);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        Assert.Equal(1, fixture.InnerCalls);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
        Assert.Equal(0, fixture.RetryCalls);
        Assert.Equal(retryAt, fixture.Developer.LatestRetryAt);
        Assert.Equal(retryCause, fixture.Developer.PendingRetryCause);
        Assert.Same(retryFeedback, fixture.Developer.AcceptedRetryFeedback);

        using var timeline = JsonDocument.Parse(WorkerProfileDispatcher.SerializeSemanticTimeline(
            fixture.Goal.Timeline, git.Worktree, Path.Combine(git.Worktree, ".orchestrator-context")));
        AssertQueuedNotes(fixture, timeline.RootElement.EnumerateArray().Skip(timelineCountBeforeIntegration));
        var brief = fixture.Kernel.BuildTaskBrief(fixture.Goal.Id, fixture.Developer.Id).Content;
        Assert.Contains("finding feedback", brief);
        Assert.Contains($"Conflicted path: {WidgetPath}", brief);
    }

    [Fact]
    public void Dispatch_FirstAttempt_RecordsAndAdmitsQueuedRoundWithoutRetry()
    {
        using var fixture = new Fixture(verifyDeveloper: false);
        var git = fixture.GitFixture;
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        Assert.Equal(RetryCause.Unknown, fixture.Developer.PendingRetryCause);
        Assert.Null(fixture.Developer.LatestRetryAt);

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        using var journal = JsonDocument.Parse(fixture.Entry.Detail!);
        var round = journal.RootElement;
        Assert.Equal(fixture.Developer.Id.Value, round.GetProperty("DeveloperTaskId").GetString());
        Assert.Null(round.GetProperty("RetryAt").Deserialize<DateTimeOffset?>());
        Assert.Equal(new[] { WidgetPath }, fixture.InnerResult!.ConflictPaths);
        Assert.Equal(fixture.InnerResult.ConflictPaths, round.GetProperty("ConflictPaths").Deserialize<string[]>());
        Assert.Equal(new[] { WidgetPath }, result.ConflictPaths);
        Assert.Empty(result.ApprovedAdditionalPaths);
        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));

        ConductorConflictIntegrationMarker.Remove(git.Worktree);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        Assert.Equal(1, fixture.InnerCalls);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
        Assert.Equal(0, fixture.RetryCalls);
        Assert.Null(fixture.Developer.LatestRetryAt);
        Assert.Equal(RetryCause.Unknown, fixture.Developer.PendingRetryCause);
        using var timeline = JsonDocument.Parse(WorkerProfileDispatcher.SerializeSemanticTimeline(
            fixture.Goal.Timeline, git.Worktree, Path.Combine(git.Worktree, ".orchestrator-context")));
        AssertQueuedNotes(fixture, timeline.RootElement.EnumerateArray());
    }

    private static void AssertQueuedNotes(Fixture fixture, IEnumerable<JsonElement> events)
    {
        var notes = events.Where(evt => evt.GetProperty("TaskId").GetString() == fixture.Developer.Id.Value &&
            evt.GetProperty("Kind").GetString() == nameof(ProgressKind.TaskNote));
        Assert.Collection(notes,
            instruction => Assert.StartsWith(PromptContextFormatter.ConflictRoundInstructionPrefix, instruction.GetProperty("Message").GetString()),
            diff => Assert.StartsWith($"Conflicted path: {WidgetPath}", diff.GetProperty("Message").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dispatch_TwoPathRound_BriefCarriesFullInstruction(bool retryPath)
    {
        using var fixture = new Fixture(files: TwoConflictFiles(), verifyDeveloper: retryPath);
        if (retryPath)
        {
            fixture.Admit();
        }
        else
        {
            var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
            Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        }

        var git = fixture.GitFixture;
        Assert.Equal(new[] { GadgetPath, WidgetPath }, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U").Trim().ReplaceLineEndings("\n").Split('\n'));
        var instruction = RecordedInstruction(fixture);
        Assert.True(instruction.Length > 240);
        Assert.DoesNotContain("[truncated", instruction);
        var brief = fixture.Kernel.BuildTaskBrief(fixture.Goal.Id, fixture.Developer.Id).Content.ReplaceLineEndings("\n");
        var sections = brief.Split("## Recent Timeline\n", StringSplitOptions.None);
        Assert.Equal(2, sections.Length);
        var timeline = sections[1].Split("\n## ", 2, StringSplitOptions.None)[0] + "\n";
        Assert.Contains($" TaskNote: {instruction}\n", timeline);
        var diffKind = retryPath ? ProgressKind.TaskRetried : ProgressKind.TaskNote;
        Assert.Matches($@"(?s) {diffKind}: Conflicted path: {GadgetPath}.*? \.\.\.\[truncated \d+ chars\]\.\.\. ", timeline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispatch_QueuedRound_AllowsDispatchAndRejectsOutsideResolutionPath(bool withRetry)
    {
        using var fixture = new Fixture(verifyDeveloper: withRetry);
        if (withRetry)
            fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
                RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.DoesNotContain("dispatch blocked", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Kernel.HumanInputRequests);

        fixture.Resolve(outside: true);
        var failure = fixture.Coordinator.Validate(fixture.Goal);
        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", failure);
        Assert.Equal(1, fixture.BuildCalls);
        fixture.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData(RetryCause.MainDriftConflict, true)]
    [InlineData(RetryCause.NewSourceFinding, false)]
    public void Marker_LegacyWithoutCause_RequiresMainDrift(RetryCause cause, bool allowed)
    {
        using var fixture = new Fixture();
        fixture.Admit();
        if (cause != RetryCause.MainDriftConflict)
            fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
                cause, authoritativeRetryFeedback: true);
        Assert.Equal(cause, fixture.Developer.PendingRetryCause);
        var git = fixture.GitFixture;
        var legacy = new
        {
            TaskId = fixture.Developer.Id.Value,
            RetryAt = Assert.IsType<DateTimeOffset>(fixture.Developer.LatestRetryAt),
            git.OriginalHead,
            MainSha = git.MainHead
        };
        File.WriteAllText(ConductorConflictIntegrationValidateTests.MarkerPath(git.Worktree), JsonSerializer.Serialize(legacy));

        Assert.Equal(allowed, ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
    }

    [Theory]
    [InlineData("TaskId")]
    [InlineData("RetryAt")]
    [InlineData("OriginalHead")]
    [InlineData("MainSha")]
    [InlineData("RetryCauseRecorded")]
    public void Marker_FirstAttempt_RejectsMismatchedAdmission(string field)
    {
        using var fixture = new Fixture(verifyDeveloper: false);
        var git = fixture.GitFixture;
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));

        var path = ConductorConflictIntegrationValidateTests.MarkerPath(git.Worktree);
        var marker = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(path)));
        marker[field] = field switch
        {
            "TaskId" => JsonValue.Create(TaskId.New().Value),
            "RetryAt" => JsonValue.Create(DateTimeOffset.UnixEpoch),
            "OriginalHead" => JsonValue.Create(git.MainHead),
            "MainSha" => JsonValue.Create(git.OriginalHead),
            "RetryCauseRecorded" => JsonValue.Create(false),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        File.WriteAllText(path, marker.ToJsonString());

        Assert.False(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("wrong head")]
    [InlineData("wrong cause")]
    [InlineData("wrong paths")]
    [InlineData("failed")]
    [InlineData("wrong retry time")]
    [InlineData("moved main")]
    public void Dispatch_NonMatchingRound_ReturnsOriginalGuardResult(string kind)
    {
        using var fixture = new Fixture();
        if (kind != "no record") Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        if (kind is "wrong head" or "wrong paths" or "failed" or "wrong retry time")
        {
            fixture.RewriteRound(root => new
            {
                OriginalHead = kind == "wrong head" ? new string('a', 40) : fixture.GitFixture.OriginalHead,
                MainSha = fixture.GitFixture.MainHead,
                ConflictPaths = kind == "wrong paths" ? new[] { WidgetPath, "src/Other.cs" } : new[] { WidgetPath },
                DeveloperTaskId = fixture.Developer.Id.Value,
                LandingGoalPrefixes = new[] { "aaaaaaaa" },
                RetryAt = kind == "wrong retry time" ? fixture.Developer.LatestRetryAt!.Value.AddTicks(1) : root.GetProperty("RetryAt").GetDateTimeOffset(),
                Admitted = false
            }, failed: kind == "failed");
        }
        if (kind == "wrong cause") fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "new source",
            RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);
        if (kind == "moved main")
        {
            File.WriteAllText(Path.Combine(fixture.GitFixture.Repository, "src/Other.cs"), "new main\n");
            Commit(fixture.GitFixture.Repository, "Main moved");
        }
        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Same(fixture.InnerResult, result);
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.False(result.CanDispatch);
        Assert.Equal(GuardText(fixture.Goal), result.Message);
        fixture.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData("Pre-existing unmerged files cause CS8300 at src/Gadget.cs:1", false)]
    [InlineData(@"CS8300 at .\src\Gadget.cs:1", true)]
    [InlineData("The conflict markers were PREEXISTING", false)]
    public void BlockerRecovery_OwnRound_RedispatchesWithFullInstruction(string blocker, bool advanceMain)
    {
        using var fixture = new Fixture(files: TwoConflictFiles());
        fixture.Admit();
        var git = fixture.GitFixture;
        Assert.Equal(new[] { GadgetPath, WidgetPath }, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U")
            .Trim().ReplaceLineEndings("\n").Split('\n'));
        var taskId = fixture.Developer.Id;
        RecordDeveloperBlocker(fixture, blocker);
        if (advanceMain)
        {
            File.WriteAllText(Path.Combine(git.Repository, "src/Other.cs"), "later main\n");
            Commit(git.Repository, "Main moved during admitted merge");
        }

        fixture.Coordinator.ReconcileOpenRound(fixture.Goal);

        Assert.Equal(2, fixture.RetryCalls);
        Assert.Equal(taskId, fixture.Developer.Id);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
        Assert.NotEqual(GoalStatus.Failed, fixture.Goal.Status);
        var note = Assert.IsType<string>(fixture.Note);
        Assert.StartsWith(PromptContextFormatter.ConflictRoundInstructionPrefix, note);
        Assert.Contains("is in progress in this worktree", note);
        Assert.Contains($"\n- {GadgetPath}\n- {WidgetPath}\n", note);
        Assert.Contains("The round succeeds only when every listed path is resolved", note);
        Assert.Contains("wrongly reported this round's own merge markers as pre-existing", note);
        Assert.Contains(fixture.Goal.Timeline, evt => evt.TaskId == taskId && evt.Kind == ProgressKind.TaskNote && evt.Message == note);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        var findings = new List<string>();
        WorkerProfileDispatcher.AddWorktreeCleanlinessFinding(findings, fixture.Developer, git.Worktree,
            () => ConductorConflictIntegration.AdmitsBlockerRetry(git.Repository, fixture.Goal, fixture.Developer, git.Worktree));
        Assert.Equal("ok: worktree holds the conductor-admitted integration merge", Assert.Single(findings));
    }

    [Fact]
    public void BlockerRecovery_SecondReport_FailsAndFirstRetryPreservesMergeArtifacts()
    {
        using var fixture = new Fixture(files: TwoConflictFiles());
        fixture.Admit();
        var git = fixture.GitFixture;
        var mergeHead = Path.GetFullPath(Git(git.Worktree, "rev-parse", "--git-path", "MERGE_HEAD").Trim(), git.Worktree);
        var marker = ConductorConflictIntegrationValidateTests.MarkerPath(git.Worktree);
        var originalMergeHead = File.ReadAllBytes(mergeHead);
        var originalMarker = File.ReadAllBytes(marker);
        var originalEntry = fixture.Entry;
        RecordDeveloperBlocker(fixture, $"CS8300 at {Path.Combine(git.Worktree, GadgetPath)}:1");

        Assert.True(fixture.Coordinator.TryRedispatchMisreportedBlocker(fixture.Goal));
        Assert.Equal(originalMergeHead, File.ReadAllBytes(mergeHead));
        Assert.Equal(originalMarker, File.ReadAllBytes(marker));
        Assert.Equal(originalEntry, fixture.Entry);

        // Recreate the coordinator so the second decision must use the durable journal claim.
        var reloaded = new ConductorConflictIntegration(fixture.Kernel, git.Repository, "main", fixture.Retry,
            _ => throw new InvalidOperationException("Expected to resume the journaled merge."));
        Assert.False(ConductorConflictIntegration.AdmitsBlockerRetry(git.Repository, fixture.Goal, fixture.Developer, git.Worktree));
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, reloaded.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        Assert.True(ConductorConflictIntegration.AdmitsBlockerRetry(git.Repository, fixture.Goal, fixture.Developer, git.Worktree));
        Assert.Equal(originalMergeHead, File.ReadAllBytes(mergeHead));
        Assert.Equal(originalMarker, File.ReadAllBytes(marker));
        Assert.Equal(originalEntry, fixture.Entry);
        RecordDeveloperBlocker(fixture, "Pre existing unmerged files");

        Assert.False(reloaded.TryRedispatchMisreportedBlocker(fixture.Goal));
        Assert.Equal(2, fixture.RetryCalls);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Developer.Status);
    }

    [Theory]
    [InlineData(true, "NuGet feed unavailable")]
    [InlineData(true, "CS8300 at another/src/Gadget.cs:1 and src/Widget.cs.bak")]
    [InlineData(true, "The conflict markers are not pre-existing")]
    [InlineData(false, "Preexisting unmerged files cause CS8300 at src/Widget.cs:1")]
    public void BlockerRecovery_IneligibleBlocker_KeepsExistingFailure(bool admitted, string blocker)
    {
        using var fixture = new Fixture(files: TwoConflictFiles(), verifyDeveloper: admitted);
        if (admitted) fixture.Admit();
        var retryCalls = fixture.RetryCalls;
        RecordDeveloperBlocker(fixture, blocker);

        Assert.False(fixture.Coordinator.TryRedispatchMisreportedBlocker(fixture.Goal));
        Assert.Equal(retryCalls, fixture.RetryCalls);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Developer.Status);
    }

    private static void RecordDeveloperBlocker(Fixture fixture, string blocker)
    {
        var developer = fixture.Developer;
        var git = fixture.GitFixture;
        var output = $"""
            WORKER_RESULT:
            files: none
            commands: none
            tests: not-run
            commit: none
            blockers: exact-blocker - {blocker}
            model_fit: OpenAI/test - adequate - deterministic fixture
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        fixture.Kernel.RecordTaskDispatch(fixture.Goal.Id, developer.Id,
            new TaskDispatchRecord("Developer", "worker", git.Worktree, DateTimeOffset.UtcNow));
        fixture.Kernel.RecordDispatchBaseCommit(fixture.Goal.Id, developer.Id, git.OriginalHead);
        fixture.Kernel.RecordDispatchExecutionResult(fixture.Goal.Id, developer.Id,
            new TaskVerificationRecord("worker", git.Worktree, 1, output, string.Empty, DateTimeOffset.UtcNow,
                WorkerResultPresent: true, HeartbeatStandardOutputBytes: output.Length));
        Assert.Equal(WorkTaskStatus.Failed, developer.Status);
        Assert.Contains(fixture.Goal.Timeline, evt => evt.TaskId == developer.Id && evt.Kind == ProgressKind.TaskFailed &&
            evt.Message == $"WORKER_RESULT reported blocker: exact-blocker - {blocker}");
    }

    internal static string GuardText(Goal goal) => $"Developer dispatch blocked: main conflicts with {GoalWorktrees.BranchName(goal.Id)} in src/Widget.cs. Conflict resolution requires semantic ownership and must be performed by the conductor or operator; do not instruct a worker to rebase or resolve the branch integration.";
}
