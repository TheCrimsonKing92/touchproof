using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;

// Parallel-safe: the write and rebase cases own their temporary trees and repositories.
public sealed class RegistryRenamedAwayRowMergeTests
{
    private const string OldPath = "src/Sample/Widget.cs";
    private const string RenamedPath = "src/Sample/Conductor/Widget.cs";
    private static readonly string BaselineRegistry = RegistryText(FileRow(OldPath, 5230, "base"), "");
    private static readonly string MainRegistry = RegistryText(FileRow(OldPath, 5240, "base"), "");
    private static readonly string BranchRegistry = RegistryText(FileRow(RenamedPath, 5230, "base"), "");

    [Fact]
    public void RenamedAwayRow_FileMissing_DropsOldRowAndKeepsBranchCeiling()
    {
        var root = Directory.CreateTempSubdirectory("ratchet-renamed-row-");
        try
        {
            var path = Path.Combine(root.FullName, SourceSizeRatchet.SourcePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, MainRegistry);

            var plan = RegistryAwareConflictMerge.TryPlan(SourceSizeRatchet.SourcePath,
                BaselineRegistry, MainRegistry, BranchRegistry, File.ReadAllBytes(path), out var reason,
                fileExists: relative => relative == RenamedPath);

            Assert.Equal("none", reason);
            Assert.NotNull(plan);
            Assert.True(RegistryAwareConflictMerge.WritePlans(root.FullName, [plan]));
            Assert.Equal(BranchRegistry, File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RenamedAwayRow_FileStillPresent_RefusesSameKey()
    {
        var plan = RegistryAwareConflictMerge.TryPlan(SourceSizeRatchet.SourcePath,
            BaselineRegistry, MainRegistry, BranchRegistry, Encoding.UTF8.GetBytes(MainRegistry), out var reason,
            fileExists: relative => relative == OldPath || relative == RenamedPath);

        Assert.Null(plan);
        Assert.Equal(RegistryAwareConflictMerge.SameKeyConflict, reason);
    }

    [Fact]
    public void RenamedAwayRow_NoExistenceCheck_RefusesSameKey()
    {
        var plan = RegistryAwareConflictMerge.TryPlan(SourceSizeRatchet.SourcePath,
            BaselineRegistry, MainRegistry, BranchRegistry, Encoding.UTF8.GetBytes(MainRegistry), out var reason);

        Assert.Null(plan);
        Assert.Equal(RegistryAwareConflictMerge.SameKeyConflict, reason);
    }

    [Fact]
    public void RebaseOntoMain_GoalRenameVersusMainRetighten_MergesWithoutOldRow()
    {
        using var fixture = new AdditiveConflictGitFixture([
            new(SourceSizeRatchet.SourcePath, BaselineRegistry, MainRegistry, BranchRegistry),
            new(OldPath, BaseText, BaseText, BaseText)
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(fixture.Worktree, RenamedPath))!);
        Git(fixture.Worktree, "mv", "--", OldPath, RenamedPath);
        Git(fixture.Worktree, "commit", "--amend", "--no-edit");

        var (result, events) = GoalWorktreeTestsRebaseRegistryAwareMerge.Rebase(fixture);

        Assert.Equal(GoalWorktreeRebaseStatus.Rebased, result.Status);
        Assert.Contains("result=merged", Assert.Single(events));
        var registry = fixture.Read(SourceSizeRatchet.SourcePath);
        Assert.DoesNotContain($"new SourceSizeCeiling(\"{OldPath}\",", registry);
        Assert.Contains($"new SourceSizeCeiling(\"{RenamedPath}\",", registry);
    }
}
