using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GitWorkspaceLaunchFixture;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Each fact owns its repository. Launch recording and the integrity labeler are scoped to the test.
public sealed class MergeTrainTreeComposerReplayTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void CleanTwoMemberStack_CompositionMatchesWorkspace() => InRepository(repo =>
    {
        var train = CleanTrain(repo);
        var result = AssertReplay(repo, train);
        Assert.Equal(2, result.Members.Count);
        Assert.Empty(result.Ejections);
    });

    [Fact]
    public void SecondMemberConflict_CompositionMatchesWorkspace() => InRepository(repo =>
    {
        var result = AssertReplay(repo, ConflictingTrain(repo));
        Assert.Single(result.Members);
        Assert.Equal(MergeTrainEjectionReason.RebaseConflict, Assert.Single(result.Ejections).Reason);
    });

    [Fact]
    public void MiddleMemberConflict_LastMemberComposesOntoSurvivingPrefix() => InRepository(repo =>
    {
        var train = ConflictingTrain(repo);
        var last = Candidate(repo, '3', "last.txt", "survives");
        var result = AssertReplay(repo, [.. train, last]);
        Assert.Equal(new[] { train[0].GoalId, last.GoalId }, result.Members.Select(member => member.GoalId));
        Assert.Equal(train[1].GoalId, Assert.Single(result.Ejections).GoalId);
    });

    [Fact]
    public void RetightenedClassMember_CompositionMatchesWorkspaceAndDiffersFromPlainMerge() => InRepository(repo =>
    {
        var path = Path.Combine(repo, SourceSizeRatchet.SourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// café 東京\nnew SourceClassCeiling(\"Widget\", 50, 3)\n" +
            "new SourceSizeCeiling(\"src/Widget.cs\", 50)\n");
        File.WriteAllText(Path.Combine(repo, "src", "Widget.cs"), "partial class Widget { }\n");
        RunGit(repo, "add", "src");
        RunGit(repo, "commit", "-m", "Seed loose ceilings");
        var first = Candidate(repo, '1', "src/Widget.cs", "partial class Widget\n{\n    int value;\n}\n");
        var second = Candidate(repo, '2', "other.txt", "other");
        var plain = RunGitOutput(repo, "merge-tree", "--write-tree", first.CandidateRevision, second.CandidateRevision).Trim();
        var result = AssertReplay(repo, [first, second]);
        Assert.NotEqual(plain, result.TreeRevision);
        var authority = RunGitOutput(repo, "show", $"{result.TreeRevision}:{SourceSizeRatchet.SourcePath}");
        Assert.Contains("new SourceClassCeiling(\"Widget\", 4, 1)", authority);
        Assert.Contains("new SourceSizeCeiling(\"src/Widget.cs\", 4)", authority);
    });

    [Fact]
    public void TwoCommitLinearMember_ReturnsNoCompositionAndInspectTreeFallsBack() => InRepository(repo =>
    {
        var train = CleanTrain(repo);
        RunGit(repo, "checkout", GoalWorktrees.BranchName(train[1].GoalId));
        File.AppendAllText(Path.Combine(repo, "second.txt"), "\nsecond commit\n");
        RunGit(repo, "commit", "-am", "Second linear change");
        var revision = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
        train[1] = train[1] with { BranchRevision = revision, CandidateRevision = revision };
        RunGit(repo, "checkout", "main");
        var main = MainRevision(repo);
        Assert.Null(MergeTrainTreeComposer.TryCompose(repo, main, train, "main"));
        ConductorGroupedGateAttempt attempt;
        using (var workspace = GoalWorktrees.CreateMergeTrainWorkspace(repo, main, train, "main"))
            attempt = Attempt(repo, main, workspace.TreeRevision, workspace.Members);
        using var recording = new Recording();
        var inspection = Inspect(repo, attempt, train);
        recording.Close(null);
        Assert.Equal((true, (string?)null), inspection);
        Assert.Contains(recording.Arguments, args => args is ["worktree", "add", ..]);
    });

    [Fact]
    public void Composition_LaunchesNoWorktreeCommandAndCreatesNoWorkspaceDirectory() => InRepository(repo =>
    {
        var train = CleanTrain(repo);
        var main = MainRevision(repo);
        var before = Directories(repo);
        using var recording = new Recording();
        var result = MergeTrainTreeComposer.TryCompose(repo, main, train, "main");
        recording.Close(null);
        Assert.NotNull(result);
        Assert.Contains(recording.Arguments, args => args.Contains("merge-tree"));
        Assert.DoesNotContain(recording.Arguments, args => args.Contains("worktree"));
        Assert.Equal(before, Directories(repo));
    });

    [Fact]
    public void InspectTree_TrainAttempt_ReportsMatchTreeAndMemberDifferencesWithoutWorkspace() => InRepository(repo =>
    {
        var train = CleanTrain(repo);
        var main = MainRevision(repo);
        var result = Assert.IsType<MergeTrainTreeComposition>(MergeTrainTreeComposer.TryCompose(repo, main, train, "main"));
        var attempt = Attempt(repo, main, result.TreeRevision, train);
        using var recording = new Recording();
        Assert.Equal((true, (string?)null), Inspect(repo, attempt, train));
        Assert.Equal((true, "tree"), Inspect(repo, attempt with { CombinedTreeRevision = main }, train));
        Assert.Equal((true, "members"), Inspect(repo, attempt with { Members = [attempt.Members[0]] }, train));
        recording.Close(null);
        Assert.DoesNotContain(recording.Arguments, args => args.Contains("worktree"));
        Assert.Empty(Directories(repo));
    });

    private static MergeTrainTreeComposition AssertReplay(string repo, MergeTrainMemberBinding[] train)
    {
        var main = MainRevision(repo);
        using var workspace = GoalWorktrees.CreateMergeTrainWorkspace(repo, main, train, "main");
        var result = Assert.IsType<MergeTrainTreeComposition>(MergeTrainTreeComposer.TryCompose(repo, main, train, "main"));
        Assert.Equal(workspace.TreeRevision, result.TreeRevision);
        Assert.Equal(workspace.Members.Select(member => member.GoalId), result.Members.Select(member => member.GoalId));
        foreach (var (expected, actual) in workspace.Members.Zip(result.Members))
            Assert.Equal(expected.LandingPaths.ToArray(), actual.LandingPaths.ToArray());
        Assert.Equal(workspace.Ejections.Count, result.Ejections.Count);
        foreach (var (expected, actual) in workspace.Ejections.Zip(result.Ejections))
        {
            Assert.Equal(expected.GoalId, actual.GoalId);
            Assert.Equal(expected.Reason, actual.Reason);
            Assert.Equal(expected.ConflictPaths.ToArray(), actual.ConflictPaths.ToArray());
        }
        return result;
    }

    private static void InRepository(Action<string> exercise)
    {
        var repo = CreateAcceptanceCohortRepository();
        try
        {
            using var labeler = AcceptanceWorkspaceIntegrityPreparer.PushIntegrityLabelerForTests(new Labeler());
            exercise(repo);
        }
        finally { DeleteDirectory(repo); }
    }

    private static string[] Directories(string repo)
    {
        var root = Path.Combine(repo, GoalWorktrees.DirectoryName);
        return Directory.Exists(root) ? Directory.GetDirectories(root).Order(StringComparer.Ordinal).ToArray() : [];
    }

    private static string MainRevision(string repo) => RunGitOutput(repo, "rev-parse", "main").Trim();

    private static MergeTrainMemberBinding[] CleanTrain(string repo) =>
        [Candidate(repo, '1', "first.txt", "first"), Candidate(repo, '2', "second.txt", "second")];

    private static MergeTrainMemberBinding[] ConflictingTrain(string repo) =>
        [Candidate(repo, '1', "café.txt", "first"), Candidate(repo, '2', "café.txt", "second")];

    private static MergeTrainMemberBinding Candidate(string repo, char digit, string path, string content)
    {
        var candidate = CreateCandidate(repo, new string(digit, 32), path, content);
        return TrainBind(candidate.GoalId, candidate.Revision, path, digit.ToString());
    }

    private static ConductorGroupedGateMember Recorded(MergeTrainMemberBinding binding) =>
        new(binding.GoalId.Value, binding.BranchRevision, binding.CandidateRevision,
            binding.LandingPaths, binding.ResourceKeys, binding.ChangeRiskTier);

    private static ConductorGroupedGateAttempt Attempt(string repo, string main, string tree,
        IReadOnlyList<MergeTrainMemberBinding> members) =>
        new("replay", "train", members.Select(Recorded).ToArray(), main, tree, "manifest", "identity",
            DateTimeOffset.UtcNow, 1, 1, "", "", "", "", "", repo, "{}");

    private static (bool Known, string? Difference) Inspect(string repo, ConductorGroupedGateAttempt attempt,
        MergeTrainMemberBinding[] train) => GroupedGateIdentityInspector.InspectTree(attempt,
            train.Select(member => Recorded(member).ToProjection(attempt.MainRevision)).ToArray(),
            repo, attempt.MainRevision, "main", CreateIsolatedCleanupContext(repo).Hooks);
}
