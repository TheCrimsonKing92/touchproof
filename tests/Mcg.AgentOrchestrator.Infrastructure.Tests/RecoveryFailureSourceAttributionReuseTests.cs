using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverTests;

// Parallel-safe: private source trees and worktree markers, with no Git processes or cache resets.
public sealed class RecoveryFailureSourceAttributionReuseTests
{
    private const int SourceFileCount = 360;
    private const int MethodsPerFile = 100;
    private const string Project = "tests/P/P.csproj";
    private const string FirstChangedPath = "tests/P/Test0.cs";
    private const string SecondChangedPath = "tests/P/Test1.cs";

    [Fact]
    public void Check_MirroredAndRepeatedWorktrees_BoundsIndexReadsAndSeesChanges()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var first = CreateGoal("aaaaaaaa");
            var second = CreateGoal("bbbbbbbb");
            var firstWorktree = GoalWorktreeLayout.WorktreePath(root, first.Id);
            var secondWorktree = GoalWorktreeLayout.WorktreePath(root, second.Id);
            foreach (var checkout in new[] { root, firstWorktree, secondWorktree })
            {
                Directory.CreateDirectory(Path.Combine(checkout, "tests/P"));
            }
            for (var index = 0; index < SourceFileCount; index++)
            {
                var path = $"tests/P/Test{index}.cs";
                var source = Source(index, $"Synthetic{index}");
                File.WriteAllText(Path.Combine(root, path), source);
                File.WriteAllText(Path.Combine(firstWorktree, path), source);
                File.WriteAllText(Path.Combine(secondWorktree, path), source);
            }
            foreach (var worktree in new[] { firstWorktree, secondWorktree })
            {
                File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
                WriteCandidateSource(worktree, FirstChangedPath, Source(0, "Candidate0"));
                WriteCandidateSource(worktree, SecondChangedPath, Source(1, "Candidate1"));
            }
            Assert.Equal(firstWorktree, GoalWorktreeLayout.TryResolve(root, first.Id));
            Assert.Equal(secondWorktree, GoalWorktreeLayout.TryResolve(root, second.Id));

            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection",
                new FindingEvidenceRequest([new(Project, "Candidate0")]), [], []);
            var driver = MakeDriver(executionDirectory: root,
                getLandingFileScopes: _ => [FirstChangedPath, SecondChangedPath]);
            var requests = new Dictionary<string, AcceptanceTestSourceResolver.Request>();
            driver.FindingFailureSources = checkout =>
            {
                var request = new AcceptanceTestSourceResolver.Request(checkout);
                requests.Add(checkout, request);
                return request;
            };

            // One enumeration per declared project per request. Only loads that need Roslyn
            // parsing are counted as reads, so a hash-only mirror comparison is outside this bound.
            Check(first, firstWorktree, expected: true, repositoryReads: SourceFileCount, worktreeReads: 2);
            Check(second, secondWorktree, expected: true, repositoryReads: 0, worktreeReads: 2);
            Check(first, firstWorktree, expected: true, repositoryReads: 0, worktreeReads: 0);
            Check(second, secondWorktree, expected: true, repositoryReads: 0, worktreeReads: 0);

            var changedFile = Path.Combine(firstWorktree, FirstChangedPath);
            var indexedWrite = File.GetLastWriteTimeUtc(changedFile);
            File.WriteAllText(changedFile, Source(0, "Unrelated0"));
            File.SetLastWriteTimeUtc(changedFile, indexedWrite.AddMinutes(1));
            Check(first, firstWorktree, expected: false, repositoryReads: 0, worktreeReads: 1);
            Check(second, secondWorktree, expected: true, repositoryReads: 0, worktreeReads: 0);
            Check(first, firstWorktree, expected: false, repositoryReads: 0, worktreeReads: 0);

            void Check(Goal goal, string worktree, bool expected, int repositoryReads, int worktreeReads)
            {
                requests.Clear();
                Assert.Equal(expected, driver.EveryFailingTestIsInsideCandidateChanges(
                    goal, batch, ["N.Candidate0.Fact0", "N.Synthetic1.Fact0"]));
                Assert.Equal(2, requests.Count);
                Assert.Equal(repositoryReads, requests[root].ReadCount);
                Assert.Equal(worktreeReads, requests[worktree].ReadCount);
                Assert.All(requests.Values, request => Assert.Equal(1, request.EnumerationCount));
            }

            void WriteCandidateSource(string worktree, string relativePath, string source)
            {
                var candidate = Path.Combine(worktree, relativePath);
                var baseline = Path.Combine(root, relativePath);
                File.WriteAllText(candidate, source);
                File.SetLastWriteTimeUtc(candidate, File.GetLastWriteTimeUtc(baseline));
                Assert.Equal(new FileInfo(baseline).Length, new FileInfo(candidate).Length);
                Assert.Equal(File.GetLastWriteTimeUtc(baseline), File.GetLastWriteTimeUtc(candidate));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Goal CreateGoal(string id) =>
        new(new GoalId(id), "Attribute synthetic candidate failures",
            [new TaskSpec(TaskId.New(), "Change synthetic tests", AgentRole.Developer)]);

    private static string Source(int index, string name)
    {
        var methods = string.Join('\n', Enumerable.Range(0, MethodsPerFile)
            .Select(n => $"    [Fact] public void Fact{n}() {{ var actual = {n} + {index}; Assert.Equal({n + index}, actual); }}"));
        return $"namespace N;\npublic sealed class {name}\n{{\n{methods}\n}}\n";
    }
}
