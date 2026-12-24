using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorConflictIntegrationRecordTests;

// Parallel-safe: each test owns an isolated real merge and journal; builds are injected.
public sealed class ConductorConflictIntegrationValidateTests
{
    private const string FindingsDirectory = "tests/Findings";
    private const string FindingTest = FindingsDirectory + "/WidgetFindingTests.cs";
    private const string VerificationPlanFile = "tests/WidgetVerificationTests.cs";
    private const string GoalOwnedPath = "src/GoalOwned.cs";
    private const string MainOwnedPath = "src/MainOwned.cs";
    private const string CandidateNewPath = "src/CandidateNew.cs";

    [Fact]
    public void Validate_CommittedResolution_CompletesRoundAfterBuild()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var head = fixture.Resolve();
        Assert.Equal(new[] { head, fixture.GitFixture.OriginalHead, fixture.GitFixture.MainHead },
            Git(fixture.GitFixture.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' '));
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(1, fixture.BuildCalls);
        Assert.Equal(GoalOperationStatus.Completed, fixture.Entry.Status);
        Assert.False(File.Exists(MarkerPath(fixture.GitFixture.Worktree)));
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(1, fixture.BuildCalls);
    }

    [Fact]
    public void Validate_NoRecord_DoesNotBuild()
    {
        using var fixture = new Fixture();
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(0, fixture.BuildCalls);
        fixture.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData("outside", "src/Other.cs", 1)]
    [InlineData("marker", "conflict marker", 0)]
    [InlineData("build", "CS0103", 1)]
    [InlineData("uncommitted", "merge still in progress", 0)]
    public void Validate_InvalidResolution_RestoresAndFailsRound(string kind, string detail, int builds)
    {
        using var fixture = new Fixture(failBuild: kind == "build");
        fixture.Admit();
        if (kind != "uncommitted") fixture.Resolve(outside: kind == "outside", marker: kind == "marker");
        var reason = fixture.Coordinator.Validate(fixture.Goal);
        Assert.StartsWith("pre-landing rebase conflict (src/Widget.cs)", reason);
        Assert.DoesNotContain("workspace rebase", reason);
        Assert.Contains(detail, reason);
        fixture.GitFixture.AssertRestored();
        Assert.Equal(builds, fixture.BuildCalls);
        Assert.Equal(kind == "outside" ? GoalOperationStatus.Begin : GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.False(File.Exists(MarkerPath(fixture.GitFixture.Worktree)));
    }

    [Fact]
    public void Validate_GoalDiffPath_AdmittedWithoutScopeWait()
    {
        using var fixture = new Fixture(files: GoalDiffFiles());
        AdmitWithOnlyWidgetConflict(fixture);
        var candidate = ResolveWithBriefScopeChanges(fixture, GoalOwnedPath);

        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));

        Assert.Equal(GoalOperationStatus.Completed, fixture.Entry.Status);
        Assert.DoesNotContain(fixture.Kernel.HumanInputRequests, ConductorConflictIntegration.IsScopeRequirement);
        Assert.Equal(1, fixture.BuildCalls);
        Assert.Equal(candidate, Git(fixture.GitFixture.Worktree, "rev-parse", "HEAD").Trim());
    }

    [Fact]
    public void Validate_PathOutsideGoalDiff_StillRaisesScopeWait()
    {
        using var fixture = new Fixture(files: GoalDiffFiles());
        AdmitWithOnlyWidgetConflict(fixture);
        var candidate = ResolveWithBriefScopeChanges(fixture, GoalOwnedPath, MainOwnedPath);

        AssertOutsideGoalDiff(fixture, candidate, MainOwnedPath);
    }

    [Fact]
    public void Validate_CandidateAddedPath_NotAdmittedByGoalDiff()
    {
        using var fixture = new Fixture(files: GoalDiffFiles());
        AdmitWithOnlyWidgetConflict(fixture);
        var git = fixture.GitFixture;
        Assert.Empty(Git(git.Worktree, "ls-tree", "--name-only", git.OriginalHead, "--", CandidateNewPath));
        var candidate = ResolveWithBriefScopeChanges(fixture, GoalOwnedPath, CandidateNewPath);

        AssertOutsideGoalDiff(fixture, candidate, CandidateNewPath);
    }

    [Theory]
    [InlineData(false, "src/Other.cs", "outside")]
    [InlineData(true, FindingTest, "inside")]
    public void Validate_ScopeOnlyCandidate_RaisesOneScopeWaitAndPreservesCandidate(
        bool inBriefScope, string path, string membership)
    {
        using var fixture = new Fixture();
        var goal = fixture.Goal;
        if (inBriefScope)
        {
            goal = RecordBriefScopeRound(fixture, findingState: null);
            Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
                fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(goal).Status);
        }
        else fixture.Admit();
        var candidate = inBriefScope ? ResolveWithBriefScopeChanges(fixture, path) : fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(goal);
        Assert.Equal(reason, fixture.Coordinator.Validate(goal));

        var wait = Assert.Single(fixture.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));
        Assert.Equal(goal.Id, wait.GoalId);
        Assert.Equal(HumanWaitKind.Other, wait.Kind);
        Assert.False(wait.IsCompleted);
        Assert.Equal($"- {path} | +1 -0 vs original merge tree | brief scope: {membership}",
            Assert.Single(wait.Question.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal))));
        Assert.Contains($"approve --path '{path}'", wait.Question);
        Assert.Contains($"candidate {candidate} preserved at {reference}", wait.Question);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        fixture.GitFixture.AssertRestored();
        Assert.Equal(1, fixture.BuildCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
    }

    [Fact]
    public void Validate_ScopeOnlyCandidate_ExactApprovalAdoptsPreservedCandidate()
    {
        using var scope = new IntegrationScopeFixture();
        var fixture = scope.Base;
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(scope.Goal).Status);
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);
        Assert.NotNull(fixture.Coordinator.Validate(scope.Goal));
        fixture.GitFixture.AssertRestored();
        var retryCalls = fixture.RetryCalls;
        var dispatches = fixture.Developer.DispatchHistory.Count;
        var approval = scope.Intent(paths: ["src/Other.cs"]);

        scope.Reload().ApplyScope(scope.Goal, approval);
        scope.Reload().ApplyScope(scope.Goal, approval);

        var git = fixture.GitFixture;
        var branch = "refs/heads/" + GoalWorktrees.BranchName(scope.Goal.Id);
        Assert.Equal(candidate, Git(git.Repository, "rev-parse", "--verify", branch).Trim());
        Assert.Equal(candidate, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(candidate, Git(git.Repository, "rev-parse", "--verify", reference).Trim());
        Assert.Equal("", Git(git.Worktree, "status", "--porcelain"));
        Assert.Equal(GoalOperationStatus.Completed, fixture.Entry.Status);
        Assert.Equal(retryCalls, fixture.RetryCalls);
        Assert.Equal(dispatches, fixture.Developer.DispatchHistory.Count);
        Assert.Equal(1, fixture.BuildCalls);
        Assert.True(Assert.Single(scope.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement)).IsCompleted);
    }

    [Fact]
    public void Validate_ScopeOnlyCandidate_OriginalOnlyKeepsOriginalHeadAndPreservedRef()
    {
        using var scope = new IntegrationScopeFixture();
        var fixture = scope.Base;
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(scope.Goal).Status);
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);
        Assert.NotNull(fixture.Coordinator.Validate(scope.Goal));
        var wait = Assert.Single(scope.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));

        scope.Owner.ApplyScope(scope.Goal, scope.Intent(IntegrationScopeAction.OriginalOnly));

        fixture.GitFixture.AssertRestored();
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.True(wait.IsCompleted);
    }

    [Theory]
    [InlineData("different")]
    [InlineData("superset")]
    [InlineData("subset")]
    public void Validate_ScopeOnlyCandidate_MismatchedApprovalDoesNotAdopt(string mismatch)
    {
        using var scope = new IntegrationScopeFixture();
        var fixture = scope.Base;
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(scope.Goal).Status);
        var candidate = mismatch == "subset"
            ? ResolveWithBriefScopeChanges(fixture, "src/Other.cs", "src/Second.cs")
            : fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);
        Assert.NotNull(fixture.Coordinator.Validate(scope.Goal));
        var wait = Assert.Single(scope.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));
        string[] paths = mismatch switch
        {
            "different" => ["src/Unused.cs"],
            "superset" => ["src/Other.cs", "src/Unused.cs"],
            _ => ["src/Other.cs"]
        };

        scope.Owner.ApplyScope(scope.Goal, scope.Intent(paths: paths));

        fixture.GitFixture.AssertRestored();
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.True(wait.IsCompleted);
    }

    [Fact]
    public void Validate_OutsidePathWithFailingBuild_RestoresWithoutScopeWait()
    {
        using var fixture = new Fixture(failBuild: true);
        fixture.Admit();
        fixture.Resolve(outside: true);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        Assert.Contains("build check: error CS0103", reason);
        fixture.GitFixture.AssertRestored();
        Assert.Equal(1, fixture.BuildCalls);
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.Empty(fixture.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));
    }

    [Fact]
    public void Validate_OutsidePathWrongParent_KeepsStaleHeadWithoutScopeWait()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var git = fixture.GitFixture;
        Git(git.Worktree, "merge", "--abort");
        File.WriteAllText(Path.Combine(git.Worktree, "src/Other.cs"), "outside\n");
        Commit(git.Worktree, "Wrong-parent resolution");
        var candidate = Git(git.Worktree, "rev-parse", "HEAD").Trim();

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("merge parent check", reason);
        Assert.Contains("branch preserved at " + candidate, reason);
        Assert.Equal(candidate, Git(git.Repository, "rev-parse", GoalWorktrees.BranchName(fixture.Goal.Id)).Trim());
        Assert.Contains(fixture.Goal.Timeline, entry => entry.Message.Contains("conflict-round-stale", StringComparison.Ordinal));
        Assert.Equal(0, fixture.BuildCalls);
        Assert.Empty(fixture.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));
    }

    [Fact]
    public void Validate_ScopeRejectedCandidate_PreservesCandidateUnderNamedRef()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        Assert.Equal("commit", Git(fixture.GitFixture.Repository, "cat-file", "-t", reference).Trim());
        Assert.Equal("src/Other.cs", Git(fixture.GitFixture.Repository, "ls-tree", "--name-only", reference, "--", "src/Other.cs").Trim());
        fixture.GitFixture.AssertRestored();
    }

    [Fact]
    public void Validate_ScopeRejectedCandidate_EscalationNamesRefAndFullSha()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.StartsWith("pre-landing rebase conflict (src/Widget.cs)", reason);
        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        Assert.Contains("branch restored to " + fixture.GitFixture.OriginalHead[..12], reason);
        Assert.Contains($"rejected candidate {candidate} preserved at {reference}", reason);
        Assert.Contains($"available for adoption by merging or cherry-picking {reference}", reason);
    }

    [Fact]
    public void Validate_PreservationRefWriteFails_LeavesBranchOnCandidate()
    {
        var commands = new List<string[]>();
        using var fixture = new Fixture(restoreGit: (worktree, args) =>
        {
            commands.Add(args);
            if (args[0] == "update-ref" && args.Any(arg => arg.StartsWith("refs/orchestrator/rejected-integration/", StringComparison.Ordinal)))
                return new GitCli.GitResult(1, "", "preservation write denied");

            var probe = InfrastructureTestSupport.RunGitProbe(worktree, args);
            return new GitCli.GitResult(probe.ExitCode!.Value, probe.StandardOutput, probe.StandardError);
        });
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);
        var branch = "refs/heads/" + GoalWorktrees.BranchName(fixture.Goal.Id);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        var attemptedWrite = Assert.Single(commands);
        Assert.Equal("update-ref", attemptedWrite[0]);
        Assert.Contains(reference, attemptedWrite);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", branch).Trim());
        Assert.Equal(candidate, Git(fixture.GitFixture.Worktree, "rev-parse", "--verify", "HEAD").Trim());
        Assert.Equal(1, InfrastructureTestSupport.RunGitProbe(fixture.GitFixture.Repository,
            ["rev-parse", "--verify", "--quiet", reference]).ExitCode);
        Assert.Contains("candidate preservation failed (preservation write denied)", reason);
        Assert.Contains($"rejected candidate {candidate}", reason);
        Assert.DoesNotContain("branch restored to", reason);
        Assert.DoesNotContain(reference, reason);
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
    }

    [Fact]
    public void Validate_FindingsRound_AcceptsBriefScopeChange()
    {
        using var fixture = new Fixture();
        var goal = RecordBriefScopeRound(fixture, ReviewFindingState.Open);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(goal).Status);
        var candidate = ResolveWithBriefScopeChanges(fixture, FindingTest, VerificationPlanFile);

        Assert.Null(fixture.Coordinator.Validate(goal));

        var git = fixture.GitFixture;
        Assert.Equal(candidate, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(candidate, Git(git.Repository, "rev-parse", GoalWorktrees.BranchName(goal.Id)).Trim());
        Assert.Equal(GoalOperationStatus.Completed, fixture.Entry.Status);
        Assert.Equal(1, fixture.BuildCalls);
    }

    [Fact]
    public void Validate_FindingsRound_RejectsAndPreservesPathOutsideBriefScope()
    {
        using var fixture = new Fixture();
        var goal = RecordBriefScopeRound(fixture, ReviewFindingState.Open);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(goal).Status);
        var snapshot = fixture.Kernel.ExportGoalSnapshot(goal.Id);
        var expandedBrief = snapshot.Tasks[0] with { Description = snapshot.Tasks[0].Description + "\n- `src/Other.cs`" };
        fixture.Kernel.ReplaceGoalWithSnapshot(snapshot with { Tasks = [expandedBrief, snapshot.Tasks[1]] });
        var candidate = ResolveWithBriefScopeChanges(fixture, FindingTest, VerificationPlanFile, "src/Other.cs");
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(Assert.Single(fixture.Kernel.Goals));

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs;", reason);
        Assert.DoesNotContain(FindingTest, reason);
        Assert.DoesNotContain(VerificationPlanFile, reason);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        fixture.GitFixture.AssertRestored();
        Assert.Equal(1, fixture.BuildCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReviewFindingState.Resolved)]
    public void Validate_RoundWithoutFindings_RejectsBriefScopeChange(ReviewFindingState? findingState)
    {
        using var fixture = new Fixture();
        var goal = RecordBriefScopeRound(fixture, findingState);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(goal).Status);
        using var round = JsonDocument.Parse(fixture.Entry.Detail!);
        Assert.Empty(round.RootElement.GetProperty("Admission").GetProperty("BriefScope").EnumerateArray());
        var candidate = ResolveWithBriefScopeChanges(fixture, FindingTest);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(goal);

        Assert.Contains($"scope check: changed outside recorded paths: {FindingTest};", reason);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        fixture.GitFixture.AssertRestored();
        Assert.Equal(1, fixture.BuildCalls);
    }

    [Fact]
    public void Record_FindingsRound_InstructionNamesBriefScopeEntries()
    {
        using var fixture = new Fixture();
        var goal = RecordBriefScopeRound(fixture, ReviewFindingState.Open);

        var instruction = Assert.Single(goal.Timeline, evt =>
            evt.TaskId == fixture.Developer.Id && evt.Kind == ProgressKind.TaskNote &&
            evt.Message.StartsWith(PromptContextFormatter.ConflictRoundInstructionPrefix, StringComparison.Ordinal));
        Assert.Contains($"You may also edit files covered by these task brief scope entries: {FindingsDirectory}, {VerificationPlanFile}.",
            instruction.Message);
        Assert.DoesNotContain("Edit only the listed paths.", instruction.Message);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(goal).Status);
        using var round = JsonDocument.Parse(fixture.Entry.Detail!);
        Assert.Equal(new[] { FindingsDirectory, VerificationPlanFile },
            round.RootElement.GetProperty("Admission").GetProperty("BriefScope").EnumerateArray().Select(entry => entry.GetString()));
    }

    private static Goal RecordBriefScopeRound(Fixture fixture, ReviewFindingState? findingState)
    {
        var snapshot = fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id);
        var developer = snapshot.Tasks[0] with
        {
            Description = $"Implement the findings fixes.\n\n## Scope\n- `{FindingsDirectory}/`",
            VerificationPlan = $"## Scope\n- `{VerificationPlanFile}`"
        };
        var tester = snapshot.Tasks[1];
        if (findingState is not null)
        {
            var finding = new ReviewFinding("widget-fix", ReviewFindingState.Open, new(WidgetPath, "Widget"),
                "Cover both Widget behaviors.", FindingSeverity.Blocking);
            var verification = new TaskVerificationSnapshot("verify", fixture.GitFixture.Worktree, 1, "", "", DateTimeOffset.UtcNow,
                MergedReviewFindings: [finding]);
            tester = tester with { LastVerification = verification, VerificationHistory = [verification] };
            if (findingState == ReviewFindingState.Resolved)
            {
                var resolved = verification with
                {
                    Command = "verify resolution",
                    ExitCode = 0,
                    MergedReviewFindings = [finding with { State = ReviewFindingState.Resolved }]
                };
                tester = tester with { LastVerification = resolved, VerificationHistory = [verification, resolved] };
            }
        }
        fixture.Kernel.ReplaceGoalWithSnapshot(snapshot with { Tasks = [developer, tester] });
        var goal = Assert.Single(fixture.Kernel.Goals);
        var recorded = fixture.Coordinator.TryRecord(goal);
        Assert.True(recorded.Started, recorded.Detail);
        return goal;
    }

    private static ConflictFile[] GoalDiffFiles() =>
    [
        new(WidgetPath, "base\n", "main\n", "goal\n"),
        new(GoalOwnedPath, "base\n", "base\n", "goal\n"),
        new(MainOwnedPath, "base\n", "main\n", "base\n")
    ];

    private static void AdmitWithOnlyWidgetConflict(Fixture fixture)
    {
        fixture.Admit();
        using var round = JsonDocument.Parse(fixture.Entry.Detail!);
        var root = round.RootElement;
        Assert.Equal(new[] { WidgetPath }, root.GetProperty("ConflictPaths").EnumerateArray().Select(item => item.GetString()));
        var admission = root.GetProperty("Admission");
        Assert.Empty(admission.GetProperty("Paths").EnumerateArray());
        Assert.Empty(admission.GetProperty("BriefScope").EnumerateArray());
    }

    private static void AssertOutsideGoalDiff(Fixture fixture, string candidate, string path)
    {
        var reference = ExpectedPreservationRef(fixture, candidate);

        var failure = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains($"scope check: changed outside recorded paths: {path};", failure);
        var wait = Assert.Single(fixture.Kernel.HumanInputRequests.Where(ConductorConflictIntegration.IsScopeRequirement));
        Assert.Equal(fixture.Goal.Id, wait.GoalId);
        Assert.False(wait.IsCompleted);
        var pathLine = Assert.Single(wait.Question.ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.StartsWith("- ", StringComparison.Ordinal)));
        Assert.StartsWith($"- {path} |", pathLine);
        Assert.EndsWith("brief scope: outside", pathLine);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        fixture.GitFixture.AssertRestored();
    }

    private static string ResolveWithBriefScopeChanges(Fixture fixture, params string[] paths)
    {
        var worktree = fixture.GitFixture.Worktree;
        File.WriteAllText(Path.Combine(worktree, WidgetPath), "main\ngoal\n");
        foreach (var path in paths)
        {
            var file = Path.Combine(worktree, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "// Finding fix\n");
        }
        var committed = new DispatchWorktreeCommitter().TryCommitWorktreeEdits(worktree, "Resolve conductor integration", [WidgetPath, .. paths]);
        Assert.True(committed.Succeeded, committed.ToString());
        var head = Git(worktree, "rev-parse", "HEAD").Trim();
        var committedPaths = Git(worktree, ["ls-tree", "-r", "--name-only", head, "--", .. paths])
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(paths.Order(StringComparer.Ordinal), committedPaths);
        return head;
    }

    private static string ExpectedPreservationRef(Fixture fixture, string candidate)
    {
        using var round = JsonDocument.Parse(fixture.Entry.Detail!);
        var roundId = round.RootElement.GetProperty("RoundId").GetString();
        Assert.False(string.IsNullOrEmpty(roundId));
        return $"refs/orchestrator/rejected-integration/{fixture.Goal.Id.Value}/{roundId}/{candidate}";
    }

    internal static string MarkerPath(string worktree) => Path.GetFullPath(
        Git(worktree, "rev-parse", "--git-path", "mcg-conductor-integration.json").Trim(), worktree);
}
