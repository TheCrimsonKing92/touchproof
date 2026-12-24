using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorDriverSharedHelpers;

// Parallel-safe: every case owns its kernel, repository, worktree and journal.
public sealed class ConductorConflictIntegrationRecordTests
{
    internal sealed class Fixture : IDisposable
    {
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal TaskSpec Developer => Goal.Tasks.First();
        internal TaskSpec Tester => Goal.Tasks.Last();
        internal AdditiveConflictGitFixture GitFixture { get; }
        internal ConductorConflictIntegration Coordinator { get; }
        internal int RetryCalls { get; private set; }
        internal int InnerCalls { get; private set; }
        internal int BuildCalls { get; private set; }
        internal string? Note { get; private set; }
        internal DeveloperBranchIntegrationResult? InnerResult { get; private set; }
        internal GoalOperationJournalEntry Entry => Assert.Single(GoalOperationJournal.Read(GitFixture.Repository, Goal.Id).LatestByOperation,
            entry => entry.Operation == ConductorConflictIntegration.OperationName);

        internal Fixture(bool tester = true, IReadOnlyList<ConflictFile>? files = null,
            Func<string, string?>? objectiveReader = null, bool failBuild = false,
            Func<string, OrchestratorBuildCheckResult>? buildCheck = null,
            Func<string, string[], GitCli.GitResult>? restoreGit = null,
            Func<string, string[], GitCli.GitResult>? mergeGit = null, bool verifyDeveloper = true,
            Func<AdditiveConflictGitFixture, DeveloperBranchIntegrationResult, DeveloperBranchIntegrationResult>? afterInner = null)
        {
            Goal = Kernel.CreateGoal("Keep the goal behavior", tester
                ? [new(TaskId.New(), "Implement", AgentRole.Developer), new(TaskId.New(), "Verify", AgentRole.Tester)]
                : [new(TaskId.New(), "Implement", AgentRole.Developer)]);
            Kernel.ActivateGoal(Goal.Id, DefaultAgents());
            if (verifyDeveloper) PassVerification(Kernel, Goal, Developer);
            GitFixture = new(files ?? [new(WidgetPath, "base\n", "main\n", "goal\n")], Goal.Id,
                mainCommitMessage: "Integrate goal/aaaaaaaa\n\nGoal: Landing A");
            var integration = new RatchetConflictDispatchIntegration(Kernel, GitFixture.Repository, "main",
                Path.Combine(GitFixture.Repository, ".orchestrator", "conduct-events.log"));
            Coordinator = new(Kernel, GitFixture.Repository, "main", Retry, goal =>
            {
                InnerCalls++;
                var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);
                return InnerResult = afterInner?.Invoke(GitFixture, result) ?? result;
            }, path =>
            {
                Assert.Equal(GitFixture.Worktree, path);
                BuildCalls++;
                return buildCheck?.Invoke(path) ?? new(true, failBuild ? 1 : 0, failBuild ? "error CS0103: missing symbol" : "build passed");
            }, objectiveReader ?? (_ => null), restoreGit: restoreGit, mergeGit: mergeGit);
        }

        internal TaskSpec Retry(GoalId goalId, TaskId taskId, string note, RetryRoundKind? kind, RetryCause cause)
        {
            RetryCalls++;
            Note = note;
            Assert.Equal(RetryCause.MainDriftConflict, cause);
            Assert.Equal(RetryRoundKind.Standard, kind);
            return Kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: kind, authoritativeRetryFeedback: true);
        }

        internal void Admit()
        {
            Assert.True(Coordinator.TryRecord(Goal).Started);
            Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, Coordinator.IntegrateMainBeforeDeveloperDispatch(Goal).Status);
        }

        internal string Resolve(bool outside = false, bool marker = false)
        {
            File.WriteAllText(Path.Combine(GitFixture.Worktree, WidgetPath), marker ? "main\ngoal\n>>>>>>> leftover\n" : "main\ngoal\n");
            var paths = new List<string> { WidgetPath };
            if (outside)
            {
                File.WriteAllText(Path.Combine(GitFixture.Worktree, "src/Other.cs"), "outside\n");
                paths.Add("src/Other.cs");
            }
            var committed = new DispatchWorktreeCommitter().TryCommitWorktreeEdits(GitFixture.Worktree, "Resolve conductor integration", paths);
            Assert.True(committed.Succeeded, committed.ToString());
            return Git(GitFixture.Worktree, "rev-parse", "HEAD").Trim();
        }

        internal void RewriteRound(Func<JsonElement, object> rewrite, bool failed = false)
        {
            using var json = JsonDocument.Parse(Entry.Detail!);
            var detail = JsonSerializer.Serialize(rewrite(json.RootElement));
            if (failed) GoalOperationJournal.Failed(GitFixture.Repository, Goal, ConductorConflictIntegration.OperationName, detail);
            else GoalOperationJournal.Begin(GitFixture.Repository, Goal, ConductorConflictIntegration.OperationName, detail);
        }
        public void Dispose() => GitFixture.Dispose();
    }

    [Fact]
    public void TryRecord_Conflict_RecordsOneRoundAndRetriesWithoutGitChanges()
    {
        using var fixture = new Fixture(objectiveReader: prefix => prefix == "aaaaaaaa" ? "Landing objective" : null);
        var result = fixture.Coordinator.TryRecord(fixture.Goal);
        Assert.True(result.Started, result.Detail);
        fixture.GitFixture.AssertRestored();
        Assert.Equal(1, fixture.RetryCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        using var record = JsonDocument.Parse(fixture.Entry.Detail!);
        var root = record.RootElement;
        Assert.Equal(fixture.GitFixture.OriginalHead, root.GetProperty("OriginalHead").GetString());
        Assert.Equal(fixture.GitFixture.MainHead, root.GetProperty("MainSha").GetString());
        Assert.Equal(new[] { WidgetPath }, root.GetProperty("ConflictPaths").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(fixture.Developer.Id.Value, root.GetProperty("DeveloperTaskId").GetString());
        Assert.Equal(fixture.Developer.LatestRetryAt, root.GetProperty("RetryAt").GetDateTimeOffset());
        Assert.Equal(new[] { "aaaaaaaa" }, root.GetProperty("LandingGoalPrefixes").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains(WidgetPath, fixture.Note);
        Assert.Contains("Landing objective", fixture.Note);
        Assert.Contains("+main", fixture.Note);
        Assert.DoesNotContain(PromptContextFormatter.ConflictRoundInstructionPrefix, fixture.Note);
    }

    internal const string GadgetPath = "src/Gadget.cs";

    internal static IReadOnlyList<ConflictFile> TwoConflictFiles() =>
        [new(WidgetPath, "base widget\n", "main widget\n", "goal widget\n"),
         new(GadgetPath, "base gadget\n", "main gadget\n", "goal gadget\n")];

    internal static string RecordedInstruction(Fixture fixture) => Assert.Single(fixture.Goal.Timeline, evt =>
        evt.TaskId == fixture.Developer.Id && evt.Kind == ProgressKind.TaskNote &&
        evt.Message.StartsWith(PromptContextFormatter.ConflictRoundInstructionPrefix, StringComparison.Ordinal)).Message;

    [Fact]
    public void TryRecord_TwoConflictPaths_RecordsConflictRoundInstruction()
    {
        using var fixture = new Fixture(files: TwoConflictFiles());
        var result = fixture.Coordinator.TryRecord(fixture.Goal);
        Assert.True(result.Started, result.Detail);

        var git = fixture.GitFixture;
        var goalId = Git(git.Worktree, "log", "-1", "--format=%h", git.OriginalHead).Trim();
        var mainId = Git(git.Worktree, "log", "-1", "--format=%h", git.MainHead).Trim();
        var mergeBase = Git(git.Worktree, "merge-base", git.OriginalHead, git.MainHead).Trim();
        var baseId = Git(git.Worktree, "rev-parse", "--short", mergeBase).Trim();
        var instruction = RecordedInstruction(fixture);
        Assert.Contains($"A merge of main ({mainId}) into the goal branch is in progress in this worktree.", instruction);
        Assert.Contains("The listed unmerged paths are this round's assigned work.", instruction);
        Assert.Contains("pre-existing fault", instruction);
        Assert.Contains($"\n- {GadgetPath}\n- {WidgetPath}\n", instruction);
        Assert.Contains($"Goal-side commits since merge base {baseId}:\n- {goalId} Goal changes\n", instruction);
        Assert.Contains($"Main-side commits since merge base {baseId}:\n- {mainId} Integrate goal/aaaaaaaa\n", instruction);
        Assert.Contains("every listed path is resolved without conflict markers", instruction);
        Assert.Contains("two-parent commit with the original goal head and recorded main as its parents", instruction);
        Assert.Contains("Before editing any other path, request integration scope through HUMAN_INPUT with the exact path and wait for an approved integration-scope amendment naming it.", instruction);
        Assert.Equal(ConductorConflictIntegration.RenderConflictRoundInstruction(git.Worktree, [GadgetPath, WidgetPath],
            git.OriginalHead, git.MainHead, mergeBase), instruction);
        Assert.DoesNotContain("A merge of main", fixture.Note);
    }

    [Fact]
    public void Record_RetryAndQueuedPaths_RecordIdenticalInstruction()
    {
        using var retry = new Fixture(files: TwoConflictFiles());
        using var queued = new Fixture(files: TwoConflictFiles(), verifyDeveloper: false);
        var git = retry.GitFixture;
        var queuedGit = queued.GitFixture;
        // Share the actual commit objects so the comparison includes every rendered short ID.
        Git(queuedGit.Repository, "fetch", "--no-tags", git.Repository, git.OriginalHead, git.MainHead);
        Git(queuedGit.Repository, "checkout", "-B", "main", git.MainHead);
        Git(queuedGit.Worktree, "checkout", "-B", GoalWorktrees.BranchName(queued.Goal.Id), git.OriginalHead);

        var retryResult = retry.Coordinator.TryRecord(retry.Goal);
        Assert.True(retryResult.Started, retryResult.Detail);
        var queuedResult = queued.Coordinator.IntegrateMainBeforeDeveloperDispatch(queued.Goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, queuedResult.Status);
        Assert.Equal(git.OriginalHead, queuedResult.OriginalCandidateSha);
        Assert.Equal(git.MainHead, queuedResult.IntegratedMainSha);
        Assert.Equal(new[] { GadgetPath, WidgetPath }, queuedResult.ConflictPaths);
        Assert.Equal(0, queued.RetryCalls);
        Assert.Equal(RecordedInstruction(retry), RecordedInstruction(queued));
    }

    [Fact]
    public void TryRecord_MissingObjective_UsesLandingGoalLine()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        Assert.Contains("Landing goal aaaaaaaa objective: Landing A", fixture.Note);
    }

    [Fact]
    public void TryRecord_LargeLandingDiff_CapsAtTwoHundredLines()
    {
        // Five header lines, one removed line and 244 added lines make a 250-line diff.
        var main = string.Concat(Enumerable.Range(0, 244).Select(index => $"main {index}\n"));
        using var fixture = new Fixture(files: [new(WidgetPath, "base\n", main, "goal\n")]);
        var diff = Git(fixture.GitFixture.Worktree, "diff", fixture.GitFixture.MainHead + "^", fixture.GitFixture.MainHead, "--", WidgetPath)
            .ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        Assert.Equal(250, diff.Length);
        Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        Assert.Contains("50 more lines omitted", fixture.Note);
        Assert.Contains(diff[199], fixture.Note);
        Assert.DoesNotContain(diff[200] + "\n", fixture.Note!.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("repeat", "repeat conflict on unchanged candidate")]
    [InlineData("dirty", "dirty worktree")]
    [InlineData("no tester", "no Tester task")]
    [InlineData("detached", "detached")]
    public void TryRecord_IneligibleCandidate_RefusesWithoutRetry(string kind, string reason)
    {
        using var fixture = new Fixture(tester: kind != "no tester");
        if (kind == "repeat") Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        if (kind == "dirty") File.WriteAllText(Path.Combine(fixture.GitFixture.Worktree, WidgetPath), "dirty\n");
        if (kind == "detached") Git(fixture.GitFixture.Worktree, "checkout", "--detach");
        var retries = fixture.RetryCalls;
        var retryAt = fixture.Developer.LatestRetryAt;
        var journalEntries = GoalOperationJournal.Read(fixture.GitFixture.Repository, fixture.Goal.Id).Entries.Count;
        var status = Git(fixture.GitFixture.Worktree, "status", "--porcelain=v1");
        var result = fixture.Coordinator.TryRecord(fixture.Goal);
        Assert.False(result.Started);
        Assert.Contains(reason, result.Detail);
        Assert.Equal(retries, fixture.RetryCalls);
        Assert.Equal(retryAt, fixture.Developer.LatestRetryAt);
        Assert.Equal(journalEntries, GoalOperationJournal.Read(fixture.GitFixture.Repository, fixture.Goal.Id).Entries.Count);
        Assert.Equal(fixture.GitFixture.OriginalHead, Git(fixture.GitFixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(status, Git(fixture.GitFixture.Worktree, "status", "--porcelain=v1"));
        Assert.Equal(1, GitCli.Run(fixture.GitFixture.Worktree, "rev-parse", "--verify", "--quiet", "MERGE_HEAD").ExitCode);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("missing paths")]
    [InlineData("dirty")]
    [InlineData("detached")]
    [InlineData("unexpected branch")]
    [InlineData("merge in progress")]
    [InlineData("repeat")]
    [InlineData("no tester")]
    public void Dispatch_IneligibleQueuedConflict_ReturnsGuardWithoutRecording(string kind)
    {
        var widget = new ConflictFile(WidgetPath, "base\n", "main\n", "goal\n");
        const string otherPath = "src/Other.cs";
        using var fixture = new Fixture(
            tester: kind != "no tester",
            files: kind == "truncated" ? [widget, new(otherPath, "base\n", "main\n", "goal\n")] : [widget],
            verifyDeveloper: kind != "repeat",
            afterInner: (git, result) =>
            {
                Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
                switch (kind)
                {
                    case "truncated":
                        Assert.Equal(new[] { otherPath, WidgetPath }, result.ConflictPaths.Order(StringComparer.Ordinal));
                        return result with { ConflictPaths = [WidgetPath] };
                    case "missing paths":
                        return result with { ConflictPaths = [] };
                    case "dirty":
                        File.WriteAllText(Path.Combine(git.Worktree, WidgetPath), "dirty\n");
                        break;
                    case "detached":
                        Git(git.Worktree, "checkout", "--detach");
                        break;
                    case "unexpected branch":
                        Git(git.Worktree, "checkout", "-b", "unexpected");
                        break;
                    case "merge in progress":
                        Assert.Equal(1, GitCli.Run(git.Worktree, "merge", "--no-commit", git.MainHead).ExitCode);
                        Git(git.Worktree, "checkout", "--ours", "--", WidgetPath);
                        Git(git.Worktree, "add", "--", WidgetPath);
                        Assert.Empty(Git(git.Worktree, "status", "--porcelain=v1"));
                        break;
                }
                return result;
            });
        if (kind != "repeat")
            fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
                RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        var candidate = fixture.GitFixture;
        if (kind == "repeat")
        {
            Assert.Null(fixture.Developer.LatestRetryAt);
            Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
                fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
            Git(candidate.Worktree, "merge", "--abort");
            ConductorConflictIntegrationMarker.Remove(candidate.Worktree);
            fixture.RewriteRound(root => root, failed: true);
            Assert.Equal(candidate.OriginalHead, Git(candidate.Worktree, "rev-parse", "HEAD").Trim());
        }
        var journalCount = GoalOperationJournal.Read(candidate.Repository, fixture.Goal.Id).Entries.Count;
        var retryAt = fixture.Developer.LatestRetryAt;

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Same(fixture.InnerResult, result);
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.False(result.CanDispatch);
        var guard = ConductorConflictIntegrationAdmissionTests.GuardText(fixture.Goal);
        if (kind == "truncated") guard = guard.Replace(WidgetPath, otherPath + ", " + WidgetPath, StringComparison.Ordinal);
        Assert.Equal(guard, result.Message);
        Assert.Equal(journalCount, GoalOperationJournal.Read(candidate.Repository, fixture.Goal.Id).Entries.Count);
        Assert.Equal(0, fixture.RetryCalls);
        Assert.Equal(retryAt, fixture.Developer.LatestRetryAt);
        var mergeHead = GitCli.Run(candidate.Worktree, "rev-parse", "--verify", "--quiet", "MERGE_HEAD");
        if (kind == "merge in progress") Assert.Equal(candidate.MainHead, mergeHead.Output.Trim());
        else Assert.Equal(1, mergeHead.ExitCode);
    }

    [Fact]
    public void TryRecord_CleanMerge_RebindsBothAcceptanceObligations()
    {
        using var fixture = new Fixture(files: [new(WidgetPath, "base\n", "base\n", "goal\n"), new("src/Other.cs", "base\n", "main\n", "base\n")]);
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, new RefinedSpec(fixture.Goal.Objective, ["one", "two"], VerificationClass.TestVerifiable, [], []));
        for (var index = 0; index < 2; index++)
            fixture.Kernel.MapCriterionEvidenceOwner(fixture.Goal.Id, index, 1, CriterionEvidenceOwner.Acceptance, "seed",
                CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: fixture.GitFixture.OriginalHead);
        var result = fixture.Coordinator.TryRecord(fixture.Goal);
        Assert.True(result.Started);
        Assert.Equal("merged main cleanly", result.Detail);
        var head = Git(fixture.GitFixture.Worktree, "rev-parse", "HEAD").Trim();
        Assert.Equal(new[] { head, fixture.GitFixture.OriginalHead, fixture.GitFixture.MainHead },
            Git(fixture.GitFixture.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' '));
        Assert.Equal(2, fixture.Goal.CriterionEvidenceObligations.Count);
        Assert.All(fixture.Goal.CriterionEvidenceObligations, item => Assert.Equal(head, item.ExpectedCandidateSha));
        Assert.Equal(0, fixture.RetryCalls);
        Assert.DoesNotContain(GoalOperationJournal.Read(fixture.GitFixture.Repository, fixture.Goal.Id).Entries, entry => entry.Operation == ConductorConflictIntegration.OperationName);
    }
}
