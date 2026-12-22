using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class MainDriftScannerTests
{
    private static readonly GoalId TestGoalId = new("main-drift");

    [Theory]
    [InlineData("unqualified")]
    [InlineData("qualified")]
    [InlineData("nested-type")]
    [InlineData("static-import")]
    [InlineData("tuple-return")]
    public void IncidentShapeCollisionIsReportedAndNewLocationUseIsNot(string shape)
    {
        var (oldOwner, newOwner, members, oldUse, newUse, identifiers) = shape switch
        {
            "unqualified" => new Incident(
                "ConductorBatchLoopTests", "ConductorBatchLoopTestsShared",
                """
                internal static object PassVerificationAt(int value) => value;
                internal static string NoStopPath() => "none";
                """,
                """
                partial class ConductorBatchLoopTests
                {
                    object Run() => (PassVerificationAt(1), NoStopPath());
                }
                """,
                """
                partial class ConductorBatchLoopTests
                {
                    object Run() => (ConductorBatchLoopTestsShared.PassVerificationAt(1),
                        ConductorBatchLoopTestsShared.NoStopPath());
                }
                """,
                ["PassVerificationAt", "NoStopPath"]),
            "qualified" => new Incident(
                "SoloRepairReplayTests", "SoloRepairReplayTestsShared",
                "internal static int Finding() => 1;",
                "class Caller { int Run() => SoloRepairReplayTests.Finding(); }",
                "class Caller { int Run() => SoloRepairReplayTestsShared.Finding(); }",
                ["Finding"]),
            "nested-type" => new Incident(
                "ConductorDriverTests", "ConductorDriverFixture",
                "internal sealed class FakeAcceptanceVerifier { }",
                "class Caller { object Run() => new ConductorDriverTests.FakeAcceptanceVerifier(); }",
                "class Caller { object Run() => new ConductorDriverFixture.FakeAcceptanceVerifier(); }",
                ["FakeAcceptanceVerifier"]),
            "static-import" => new Incident(
                "ConductorDriverTests", "ConductorDriverFixture",
                """
                internal static int Accept() => 1;
                internal static int Finding() => 2;
                """,
                """
                using static ConductorDriverTests;
                class Caller { int Run() => Accept() + Finding(); }
                """,
                """
                using static ConductorDriverFixture;
                class Caller { int Run() => Accept() + Finding(); }
                """,
                ["Accept", "Finding"]),
            "tuple-return" => new Incident(
                "ConductorBatchLoopTests", "ConductorBatchLoopTestsShared",
                """
                protected internal static (int Count, (int X, int Y) Point) SimpleGoal(int seed) => (seed, (1, 2));
                internal (int X, int Y) ReadPoint() => (1, 2);
                """,
                """
                partial class ConductorBatchLoopTests
                {
                    static int ReadCount() => SimpleGoal(3).Count;
                    int Run() => ReadPoint().Y;
                }
                """,
                """
                partial class ConductorBatchLoopTests
                {
                    static int ReadCount() => ConductorBatchLoopTestsShared.SimpleGoal(3).Count;
                    int Run() => new ConductorBatchLoopTestsShared().ReadPoint().Y;
                }
                """,
                ["SimpleGoal", "ReadPoint"]),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        using var repo = new Repository();
        var goalPath = $"Tests/{oldOwner}.cs";
        const string mainPath = "Tests/New callers.cs";
        repo.Write(goalPath, $"partial class {oldOwner}\n{{\n{members}\n}}\n");
        var branchPoint = repo.Commit("Original declaration location");
        repo.Git("checkout", "-b", "goal");
        repo.Write(goalPath, $"partial class {oldOwner} {{ }}\n");
        repo.Write($"Tests/{newOwner}.cs", $"class {newOwner}\n{{\n{members}\n}}\n");
        var goal = repo.Commit("Move declarations");
        repo.Git("checkout", "main");
        repo.Write(mainPath, oldUse);
        var oldLocationMain = repo.Commit("Call original location");
        repo.Git("checkout", "-b", "new-location", branchPoint);
        repo.Write(mainPath, newUse);
        var newLocationMain = repo.Commit("Call moved location");
        repo.Git("checkout", "goal");

        var collision = repo.Scan("main");

        Assert.Equal(TestGoalId, collision.GoalId);
        Assert.Equal(branchPoint, collision.MergeBase);
        Assert.Equal(goal, collision.GoalRevision);
        Assert.Equal(oldLocationMain, collision.MainRevision);
        Assert.Empty(collision.ConflictPaths);
        Assert.True(collision.HasDrift);
        Assert.Equal(identifiers.Order(StringComparer.Ordinal)
            .Select(identifier => new MainDriftSymbolCollision(identifier, goalPath, oldLocationMain, mainPath)),
            collision.Collisions);

        var control = repo.Scan("new-location");

        Assert.Equal(newLocationMain, control.MainRevision);
        Assert.Equal(branchPoint, control.MergeBase);
        Assert.Empty(control.ConflictPaths);
        Assert.Empty(control.Collisions);
        Assert.False(control.HasDrift);
    }

    [Fact]
    public void ConflictingLineEditsReportConflictPathAndLeaveWorktreeUntouched()
    {
        using var repo = new Repository();
        const string path = "docs/shared notes.txt";
        repo.Write(path, "Original\n");
        var branchPoint = repo.Commit("Original line");
        repo.Git("checkout", "-b", "goal");
        repo.Write(path, "Goal edit\n");
        var goal = repo.Commit("Edit line on goal");
        repo.Git("checkout", "main");
        repo.Write(path, "Main edit\n");
        var main = repo.Commit("Edit same line on main");
        repo.Git("checkout", "goal");
        Assert.Empty(repo.Git("status", "--porcelain"));
        var objects = repo.Git("count-objects", "-v");

        var receipt = repo.Scan("main");

        Assert.Equal(branchPoint, receipt.MergeBase);
        Assert.Equal(new[] { path }, receipt.ConflictPaths);
        Assert.Empty(receipt.Collisions);
        Assert.True(receipt.HasDrift);
        Assert.Empty(repo.Git("status", "--porcelain"));
        Assert.Equal(goal, repo.Git("rev-parse", "HEAD"));
        Assert.Equal("refs/heads/goal", repo.Git("symbolic-ref", "HEAD"));
        Assert.Equal(goal, repo.Git("rev-parse", "refs/heads/goal"));
        Assert.Equal(main, repo.Git("rev-parse", "refs/heads/main"));
        Assert.Equal(objects, repo.Git("count-objects", "-v"));
    }

    [Fact]
    public void UnrelatedMainCommitProducesNoConflictsOrCollisions()
    {
        using var repo = new Repository();
        repo.Write("Original.cs", "class Original { internal static int Finding() => 1; }\n");
        var branchPoint = repo.Commit("Original helper");
        repo.Git("checkout", "-b", "goal");
        repo.Write("Original.cs", "class Original { }\n");
        repo.Write("Moved.cs", "class Moved { internal static int Finding() => 1; }\n");
        repo.Commit("Move helper");
        repo.Git("checkout", "main");
        repo.Write("Unrelated.cs", "class Unrelated { int Read() => 2; }\n");
        var main = repo.Commit("Add unrelated code");
        repo.Git("checkout", "goal");

        var receipt = repo.Scan(main);

        Assert.Equal(branchPoint, receipt.MergeBase);
        Assert.Empty(receipt.ConflictPaths);
        Assert.Empty(receipt.Collisions);
        Assert.False(receipt.HasDrift);
    }

    [Fact]
    public void GoalAlreadyContainingMainProducesNoConflictsOrCollisions()
    {
        using var repo = new Repository();
        repo.Write("Original.cs", "class Original { internal static int Finding() => 1; }\n");
        repo.Commit("Original helper");
        repo.Git("checkout", "-b", "goal");
        repo.Write("Original.cs", "class Original { }\n");
        repo.Write("Moved.cs", "class Moved { internal static int Finding() => 1; }\n");
        repo.Commit("Move helper");
        repo.Git("checkout", "main");
        repo.Write("Caller.cs", "class Caller { int Run() => Original.Finding(); }\n");
        var main = repo.Commit("Use original helper");
        repo.Git("checkout", "goal");
        repo.Git("merge", "--no-ff", "--no-commit", "main");
        repo.Write("Caller.cs", "class Caller { int Run() => Moved.Finding(); }\n");
        var goal = repo.Commit("Integrate main and update caller");

        var receipt = repo.Scan("main");

        Assert.Equal(main, receipt.MergeBase);
        Assert.Equal(main, receipt.MainRevision);
        Assert.Equal(goal, receipt.GoalRevision);
        Assert.Empty(receipt.ConflictPaths);
        Assert.Empty(receipt.Collisions);
        Assert.False(receipt.HasDrift);
    }

    private sealed record Incident(
        string OldOwner, string NewOwner, string Members, string OldUse, string NewUse, string[] Identifiers);

    private sealed class Repository : IDisposable
    {
        private readonly string root = InfrastructureTestSupport.CreateTempDirectory();

        public Repository()
        {
            try
            {
                Git("init", "--template=");
                Git("checkout", "-b", "main");
                Git("config", "user.email", "test@example.com");
                Git("config", "user.name", "Test User");
                Git("config", "commit.gpgsign", "false");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Write(string path, string contents)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
        }

        public string Commit(string message)
        {
            Git("add", ".");
            Git("commit", "-m", message);
            return Git("rev-parse", "HEAD");
        }

        public string Git(params string[] args)
        {
            var result = InfrastructureTestSupport.RunGitProbe(root, args);
            Assert.True(result.Succeeded, $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StandardError}");
            return result.StandardOutput.TrimEnd('\r', '\n');
        }

        public MainDriftReceipt Scan(string main) => new MainDriftScanner().Scan(TestGoalId, root, main, "goal");

        public void Dispose() => RecursiveDirectoryRemoval.Delete(root);
    }
}
