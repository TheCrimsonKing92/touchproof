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
    public void Check_RecordedSizeWorktrees_ParseOnlyChangedPathsWithoutEnumeration()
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
                File.WriteAllText(Path.Combine(worktree, FirstChangedPath), Source(0, "Candidate0"));
                File.WriteAllText(Path.Combine(worktree, SecondChangedPath), Source(1, "Candidate1"));
            }
            Assert.Equal(firstWorktree, GoalWorktreeLayout.TryResolve(root, first.Id));
            Assert.Equal(secondWorktree, GoalWorktreeLayout.TryResolve(root, second.Id));

            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection",
                new FindingEvidenceRequest([new(Project, "Candidate0")]), [], []);
            var driver = MakeDriver(executionDirectory: root,
                getLandingFileScopes: _ => [FirstChangedPath, SecondChangedPath]);
            var requests = new Dictionary<string, AcceptanceTestSourceResolver.Request>();
            var reads = new List<string>();
            driver.FindingFailureSources = checkout =>
            {
                var request = new AcceptanceTestSourceResolver.Request(checkout,
                    enumerate: _ => throw new InvalidOperationException("Attribution must not enumerate source files."),
                    read: path =>
                    {
                        reads.Add(path);
                        return File.ReadAllText(path);
                    });
                requests.Add(checkout, request);
                return request;
            };

            Check(first, firstWorktree, expected: true);
            Check(second, secondWorktree, expected: true);

            File.WriteAllText(Path.Combine(firstWorktree, FirstChangedPath), Source(0, "Unrelated0"));
            Check(first, firstWorktree, expected: false);
            Check(second, secondWorktree, expected: true);

            void Check(Goal goal, string worktree, bool expected)
            {
                requests.Clear();
                reads.Clear();
                Assert.Equal(expected, driver.EveryFailingTestIsInsideCandidateChanges(
                    goal, batch, ["N.Candidate0.Fact0", "N.Synthetic1.Fact0"]));
                Assert.Equal(2, requests.Count);
                var eligible = new[] { root, worktree }
                    .SelectMany(checkout => new[] { FirstChangedPath, SecondChangedPath }
                        .Select(path => Path.GetFullPath(Path.Combine(checkout, path))))
                    .Where(File.Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert.All(requests.Values, request => Assert.Equal(0, request.EnumerationCount));
                Assert.InRange(requests.Values.Sum(request => request.ReadCount), 1, eligible.Count);
                Assert.Equal(requests.Values.Sum(request => request.ReadCount), reads.Count);
                Assert.All(reads, path => Assert.Contains(path, eligible));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_RevisionPair_ReusesVerdictsAndRecomputesWhenEitherRevisionChanges()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var worktree = GoalWorktreeLayout.WorktreePath(root, goal.Id);
            Directory.CreateDirectory(Path.Combine(worktree, "tests/P"));
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
            var changedFile = Path.Combine(worktree, FirstChangedPath);
            File.WriteAllText(changedFile, Source(0, "Candidate0"));
            Assert.Equal(worktree, GoalWorktreeLayout.TryResolve(root, goal.Id));

            var selections = new FindingEvidenceSelection[] { new(Project, "Candidate0"), new("tests/Q/Q.csproj", "Other") };
            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection",
                new FindingEvidenceRequest(selections), [], []);
            string[] failures = ["N.Candidate0.Fact0", "N.Candidate0.Fact1"];
            var candidate = "candidate-1";
            var integrationBase = "integration-1";
            var revisionReads = 0;
            var landingReads = 0;
            var sourceRequests = 0;
            var sourceReads = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                landingReads++;
                return [FirstChangedPath];
            });
            driver.RecoveryCandidateRevision = _ => { revisionReads++; return candidate; };
            driver.PreTesterMainRevision = _ => { revisionReads++; return integrationBase; };
            driver.FindingFailureSources = checkout =>
            {
                sourceRequests++;
                return new(checkout, read: path =>
                {
                    sourceReads++;
                    return File.ReadAllText(path);
                });
            };

            Check(batch, failures, expected: true, computes: true);
            var reordered = batch with
            {
                TypedRequest = new FindingEvidenceRequest([selections[1], new("tests/P/./P.csproj", "Candidate0")])
            };
            Check(reordered, failures.Reverse().ToArray(), expected: true, computes: false);
            File.WriteAllText(changedFile, Source(0, "Unrelated0"));
            Check(batch, failures, expected: true, computes: false);

            candidate = "candidate-2";
            Check(batch, failures, expected: false, computes: true);
            File.WriteAllText(changedFile, Source(0, "Candidate0"));
            Check(batch, failures, expected: false, computes: false);

            integrationBase = "integration-2";
            Check(batch, failures, expected: true, computes: true);

            void Check(FindingEvidenceBatch request, IReadOnlyList<string> identities, bool expected, bool computes)
            {
                landingReads = sourceRequests = sourceReads = revisionReads = 0;
                Assert.Equal(expected, driver.EveryFailingTestIsInsideCandidateChanges(
                    goal, request, identities, new(candidate, integrationBase)));
                Assert.Equal(computes ? 4 : 0, revisionReads);
                Assert.Equal(computes ? 1 : 0, landingReads);
                Assert.Equal(computes ? 2 : 0, sourceRequests);
                Assert.Equal(computes ? 1 : 0, sourceReads);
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
