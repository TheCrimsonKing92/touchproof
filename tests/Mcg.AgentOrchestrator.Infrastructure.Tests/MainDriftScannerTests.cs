using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class MainDriftScannerTests
{
    private static readonly GoalId TestGoalId = new("main-drift");
    private static readonly TimeSpan ScanWatchdog = TimeSpan.FromSeconds(30);
    private const string MainRevision = "1111111111111111111111111111111111111111";
    private const string NextMainRevision = "2222222222222222222222222222222222222222";
    private const string GoalRevision = "3333333333333333333333333333333333333333";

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
                "class Caller { int Run() => SoloRepairReplaySupport.Finding(); }",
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
        Assert.Empty(receipt.Overlaps);
        Assert.False(receipt.HasDrift);
    }

    [Theory]
    [InlineData("Finding(long value)", false)]
    [InlineData("Renamed(int value)", true)]
    public void ChangedDeclarationReferencedByMainRoundTripsOverlap(string newSignature, bool renamed)
    {
        using var repo = new Repository();
        using var fixture = new ReceiptFixture();
        repo.Write("Original.cs", "class Original\n{\n    internal static int Finding(int value) => 1;\n}\n");
        repo.Commit("Declare helper");
        repo.Git("checkout", "-b", "goal");
        repo.Write("Original.cs", $"class Original\n{{\n    internal static int {newSignature} => 1;\n}}\n");
        repo.Commit("Change declaration");
        repo.Git("checkout", "main");
        repo.Write("Caller.cs", """
            class Caller
            {
                int First() => Original.Finding(1);
                int Second() => Original.Finding(2);
                int Unrelated() => Original.FindingElsewhere(3);
            }
            """);
        var main = repo.Commit("Reference original declaration");

        var receipt = repo.Scan(main);
        fixture.Store.Write(receipt);
        var stored = fixture.Read(TestGoalId);

        Assert.Equal(new MainDriftSymbolOverlap("Finding", "Original.cs", main, "Caller.cs"),
            Assert.Single(receipt.Overlaps));
        Assert.Equal<MainDriftSymbolOverlap>(receipt.Overlaps, stored.Overlaps);
        Assert.Empty(stored.ConflictPaths);
        Assert.Equal(renamed ? 1 : 0, stored.Collisions.Count);
        Assert.Equal(renamed, receipt.HasDrift);
        Assert.Equal(renamed, stored.HasDrift);
    }

    [Fact]
    public void BodyOnlyEditDoesNotCountEnclosingDeclarationAsOverlap()
    {
        using var repo = new Repository();
        repo.Write("Original.cs", "class Original\n{\n    internal static int Finding()\n    {\n        return 1;\n    }\n}\n");
        repo.Commit("Declare helper");
        repo.Git("checkout", "-b", "goal");
        repo.Write("Original.cs", "class Original\n{\n    internal static int Finding()\n    {\n        return 2;\n    }\n}\n");
        repo.Commit("Change method body");
        repo.Git("checkout", "main");
        repo.Write("Caller.cs", "class Caller { int Run() => Original.Finding(); }\n");
        var main = repo.Commit("Call helper");

        Assert.Empty(repo.Scan(main).Overlaps);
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

    [Fact]
    public void ReceiptStoreRoundTripsConflictPathsAndCollisions()
    {
        using var fixture = new ReceiptFixture();
        var expected = NewReceipt(TestGoalId, MainRevision, GoalRevision) with
        {
            ConflictPaths = ["src/Z.cs", "other/Quoted name.cs"],
            Collisions =
            [
                new("MovedHelper", "src/Z.cs", MainRevision, "src/Caller.cs"),
                new("OtherHelper", "src/A.cs", NextMainRevision, "src/OtherCaller.cs")
            ]
        };

        fixture.Store.Write(expected);

        var actual = fixture.Read(TestGoalId);
        Assert.Equal(expected.GoalId, actual.GoalId);
        Assert.Equal(expected.MainRevision, actual.MainRevision);
        Assert.Equal(expected.GoalRevision, actual.GoalRevision);
        Assert.Equal(expected.MergeBase, actual.MergeBase);
        Assert.Equal<string>(expected.ConflictPaths, actual.ConflictPaths);
        Assert.Equal<MainDriftSymbolCollision>(expected.Collisions, actual.Collisions);
        Assert.True(actual.HasDrift);
        using var json = JsonDocument.Parse(File.ReadAllText(fixture.ReceiptPath(TestGoalId)));
        Assert.Equal(TestGoalId.Value, json.RootElement.GetProperty("goalId").GetString());
    }

    [Fact]
    public void ReceiptStoreKeepsOneFilePerGoalAcrossRewrites()
    {
        using var fixture = new ReceiptFixture();
        fixture.Store.Write(NewReceipt(TestGoalId, MainRevision, GoalRevision));
        fixture.Store.Write(NewReceipt(TestGoalId, NextMainRevision, GoalRevision));

        Assert.Equal(fixture.ReceiptPath(TestGoalId), Assert.Single(Directory.GetFiles(fixture.ReceiptDirectory)));
        Assert.Equal(NextMainRevision, fixture.Read(TestGoalId).MainRevision);
    }

    [Fact]
    public void ReceiptStoreRejectsLegacyShapeWithoutOverlaps()
    {
        using var fixture = new ReceiptFixture();
        fixture.Store.Write(NewReceipt(TestGoalId, MainRevision, GoalRevision));
        var path = fixture.ReceiptPath(TestGoalId);
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(document.Remove("overlaps"));
        File.WriteAllText(path, document.ToJsonString());

        Assert.Null(fixture.Store.Read(TestGoalId));
    }

    [Fact]
    public void ReceiptStoreReturnsNothingForUnknownOrCorruptReceipt()
    {
        using var fixture = new ReceiptFixture();
        Assert.Null(fixture.Store.Read(TestGoalId));
        fixture.Store.Write(NewReceipt(TestGoalId, MainRevision, GoalRevision));
        Assert.Null(fixture.Store.Read(new GoalId("unknown")));

        var path = fixture.ReceiptPath(TestGoalId);
        var valid = File.ReadAllText(path);
        File.WriteAllText(path, "{");
        Assert.Null(fixture.Store.Read(TestGoalId));

        File.WriteAllText(path, valid.Replace("\"conflictPaths\":[]", "\"conflictPaths\":null", StringComparison.Ordinal));
        Assert.Null(fixture.Store.Read(TestGoalId));

        File.WriteAllText(path, valid.Replace("\"main-drift\"", "\"different-goal\"", StringComparison.Ordinal));
        Assert.Null(fixture.Store.Read(TestGoalId));
    }

    [Fact]
    public async Task ScanServiceStoresOneReceiptPerInFlightGoalWithWorktree()
    {
        using var fixture = new ReceiptFixture();
        var other = new GoalId("other-goal");
        var noWorktree = new GoalId("no-worktree");
        var scanned = new List<GoalId>();
        var service = fixture.CreateService(id => id == noWorktree ? null : id.Value, (id, _, main, goal) =>
        {
            scanned.Add(id);
            return NewReceipt(id, main, goal);
        });

        await fixture.Start(service, MainRevision, [TestGoalId, noWorktree, other]).WaitAsync(ScanWatchdog);

        Assert.Equal(new[] { TestGoalId, other }, scanned);
        Assert.Equal(MainRevision, fixture.Read(TestGoalId).MainRevision);
        Assert.Equal(GoalRevision, fixture.Read(other).GoalRevision);
        Assert.Null(fixture.Store.Read(noWorktree));
        Assert.Equal(2, Directory.GetFiles(fixture.ReceiptDirectory).Length);
    }

    [Fact]
    public async Task ScanServiceSkipsScannerWhenStoredReceiptMatchesBothRevisions()
    {
        using var fixture = new ReceiptFixture();
        fixture.Store.Write(NewReceipt(TestGoalId, MainRevision, GoalRevision));
        var calls = 0;
        MainDriftReceipt Scan(GoalId id, string worktree, string main, string goal)
        {
            calls++;
            return NewReceipt(id, main, goal);
        }

        var matching = fixture.CreateService(id => id.Value, Scan);
        await fixture.Start(matching, MainRevision, [TestGoalId]).WaitAsync(ScanWatchdog);
        Assert.Equal(0, calls);

        // A fresh service can schedule the same main revision against persisted receipts.
        const string advancedGoal = "4444444444444444444444444444444444444444";
        var changedGoal = fixture.CreateService(id => id.Value, Scan, (_, _) => advancedGoal);
        await fixture.Start(changedGoal, MainRevision, [TestGoalId]).WaitAsync(ScanWatchdog);
        Assert.Equal(1, calls);
        Assert.Equal(advancedGoal, fixture.Read(TestGoalId).GoalRevision);
    }

    [Fact]
    public async Task ScanServiceRemovesReceiptsForTerminalOrWorktreeLessGoals()
    {
        using var fixture = new ReceiptFixture();
        var terminal = new GoalId("terminal-goal");
        var lostWorktree = new GoalId("lost-worktree");
        foreach (var id in new[] { terminal, lostWorktree, TestGoalId })
            fixture.Store.Write(NewReceipt(id, MainRevision, GoalRevision));

        var service = fixture.CreateService(id => id == lostWorktree ? null : id.Value,
            (id, _, main, goal) => NewReceipt(id, main, goal));
        await fixture.Start(service, NextMainRevision, [lostWorktree, TestGoalId]).WaitAsync(ScanWatchdog);

        Assert.Null(fixture.Store.Read(terminal));
        Assert.Null(fixture.Store.Read(lostWorktree));
        Assert.Equal(fixture.ReceiptPath(TestGoalId), Assert.Single(Directory.GetFiles(fixture.ReceiptDirectory)));
        Assert.Equal(NextMainRevision, fixture.Read(TestGoalId).MainRevision);
    }

    [Fact]
    public async Task ScanServiceStartsOffTickOnlyForNewMainRevisionAfterPreviousScanFinishes()
    {
        using var fixture = new ReceiptFixture();
        using var scannerEntered = new ManualResetEventSlim();
        using var releaseScanner = new ManualResetEventSlim();
        var scannerThread = 0;
        var calls = 0;
        var service = fixture.CreateService(id => id.Value, (id, _, main, goal) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                scannerThread = Environment.CurrentManagedThreadId;
                scannerEntered.Set();
                Assert.True(releaseScanner.Wait(ScanWatchdog), "The test did not release the first drift scan.");
            }
            return NewReceipt(id, main, goal);
        });

        var callerThread = Environment.CurrentManagedThreadId;
        var first = fixture.Start(service, MainRevision, [TestGoalId]);
        try
        {
            Assert.True(scannerEntered.Wait(ScanWatchdog), "The first drift scan did not enter the scanner.");
            Assert.NotEqual(callerThread, scannerThread);
            Assert.False(first.IsCompleted);
            Assert.Same(first, Assert.Single(fixture.Drain.Tasks));
            Assert.Null(service.TryStart(MainRevision, [TestGoalId], fixture.Drain));
            Assert.Null(service.TryStart(NextMainRevision, [TestGoalId], fixture.Drain));
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            releaseScanner.Set();
            await first.WaitAsync(ScanWatchdog);
        }

        Assert.Equal(MainRevision, fixture.Read(TestGoalId).MainRevision);
        Assert.Null(service.TryStart(MainRevision, [TestGoalId], fixture.Drain));
        await fixture.Start(service, NextMainRevision, [TestGoalId]).WaitAsync(ScanWatchdog);

        Assert.Equal(2, calls);
        Assert.Equal(NextMainRevision, fixture.Read(TestGoalId).MainRevision);
    }

    [Fact]
    public async Task ScanServiceIsolatesOneGoalScannerFailureAndLogsOneLine()
    {
        using var fixture = new ReceiptFixture();
        var broken = new GoalId("broken-goal");
        var next = new GoalId("next-goal");
        fixture.Store.Write(NewReceipt(broken, MainRevision, GoalRevision));
        var original = File.ReadAllText(fixture.ReceiptPath(broken));
        var service = fixture.CreateService(id => id.Value, (id, _, main, goal) => id == broken
            ? throw new InvalidOperationException("Scanner failed for this goal.")
            : NewReceipt(id, main, goal));

        var scan = fixture.Start(service, NextMainRevision, [TestGoalId, broken, next]);
        Assert.Equal(PostLandingCanaryDisposition.NotTriggered, await scan.WaitAsync(ScanWatchdog));

        Assert.Equal(original, File.ReadAllText(fixture.ReceiptPath(broken)));
        Assert.Equal(NextMainRevision, fixture.Read(TestGoalId).MainRevision);
        Assert.Equal(NextMainRevision, fixture.Read(next).MainRevision);
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(fixture.LogPath)));
        Assert.Equal("main-drift-scan", entry.RootElement.GetProperty("eventKind").GetString());
        Assert.Equal(broken.Value, entry.RootElement.GetProperty("goalId").GetString());
        Assert.Contains("Scanner failed for this goal.", entry.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ScanServiceStoresNoDriftReceiptWhenMainHasNoCommitsBeyondMergeBase()
    {
        using var fixture = new ReceiptFixture();
        using var repo = new Repository();
        repo.Write("Original.cs", "class Original { }\n");
        var main = repo.Commit("Branch point");
        var worktree = GoalWorktrees.WorktreePath(repo.Root, TestGoalId);
        Directory.CreateDirectory(Path.GetDirectoryName(worktree)!);
        repo.Git("worktree", "add", "-b", GoalWorktrees.BranchName(TestGoalId), worktree, main);
        File.WriteAllText(Path.Combine(worktree, "Goal.cs"), "class GoalChange { }\n");
        repo.Git("-C", worktree, "add", "Goal.cs");
        repo.Git("-C", worktree, "commit", "-m", "Advance goal only");
        var goal = repo.Git("-C", worktree, "rev-parse", "HEAD");
        Assert.NotEqual(main, goal);
        Assert.Equal(worktree, GoalWorktrees.TryResolve(repo.Root, TestGoalId));

        var workspace = OrchestratorWorkspace.ForDirectory(repo.Root) with
        {
            OrchestratorDirectory = fixture.Root,
            LogDirectory = fixture.Root,
            IntegrationBranch = "main"
        };
        var service = MainDriftScanService.ForWorkspace(workspace);
        await fixture.Start(service, main, [TestGoalId]).WaitAsync(ScanWatchdog);

        var receipt = fixture.Read(TestGoalId);
        Assert.Equal(main, receipt.MainRevision);
        Assert.Equal(goal, receipt.GoalRevision);
        Assert.Equal(main, receipt.MergeBase);
        Assert.False(receipt.HasDrift);
        Assert.Empty(receipt.ConflictPaths);
        Assert.Empty(receipt.Collisions);
    }

    private static MainDriftReceipt NewReceipt(GoalId id, string main, string goal) =>
        new(id, main, goal, "5555555555555555555555555555555555555555", [], []);

    private sealed class ReceiptFixture : IDisposable
    {
        public string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();
        public MainDriftReceiptStore Store { get; }
        public CanaryLoopDrain Drain { get; } = new(null, ScanWatchdog, TimeSpan.Zero, TimeProvider.System, _ => { });
        public string ReceiptDirectory => Path.Combine(Root, "main-drift-receipts");
        public string LogPath => Path.Combine(Root, "conduct-events.log");

        public ReceiptFixture() => Store = new MainDriftReceiptStore(Root);

        public string ReceiptPath(GoalId id) => Path.Combine(ReceiptDirectory, id.Value + ".json");

        public MainDriftReceipt Read(GoalId id) => Assert.IsType<MainDriftReceipt>(Store.Read(id));

        public MainDriftScanService CreateService(Func<GoalId, string?> worktree,
            Func<GoalId, string, string, string, MainDriftReceipt> scan,
            Func<GoalId, string, string>? revision = null) =>
            new(Store, LogPath, worktree, revision ?? ((_, _) => GoalRevision), scan);

        public Task<PostLandingCanaryDisposition> Start(MainDriftScanService service, string main, GoalId[] goals)
        {
            var scan = service.TryStart(main, goals, Drain);
            Assert.NotNull(scan);
            return scan;
        }

        public void Dispose() => RecursiveDirectoryRemoval.Delete(Root);
    }

    private sealed record Incident(
        string OldOwner, string NewOwner, string Members, string OldUse, string NewUse, string[] Identifiers);

    private sealed class Repository : IDisposable
    {
        private readonly string root = InfrastructureTestSupport.CreateTempDirectory();
        public string Root => root;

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
