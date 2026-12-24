using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe: private source trees and worktree markers, with no Git processes or cache resets.
public sealed class RecoveryFailureSourceAttributionReuseTests
{
    private static readonly TimeSpan ReadHangLimit = TimeSpan.FromSeconds(30);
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

    [Fact]
    public void Check_FailureMessageEvidence_RecomputesWhenMessagesChangeAndReusesWhenEqual()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var batch = PrepareBackgroundRead(root, goal);
            const string changedManifest = "tests/P/CandidateManifest.json";
            const string deletedManifest = "tests/P/DeletedManifest.json";
            File.WriteAllText(Path.Combine(GoalWorktreeLayout.WorktreePath(root, goal.Id), changedManifest), "{}");
            const string declared = "N.Candidate0.Fact0";
            const string guard = "N.GuardShapedOther.Fact0";
            const string matchingMessage = "Missing registration in tests/P/CandidateManifest.json";
            const string unmatchedMessage = "Missing registration in tests/P/DeletedManifest.json";
            string[] identities = [declared, guard];
            var revisions = new RecoveryFailureSourceVerdictMemo.RevisionPair("candidate-1", "integration-1");
            var landingReads = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                landingReads++;
                return [FirstChangedPath, changedManifest, deletedManifest];
            });

            Check(null, expected: false, expectedReads: 1);
            Check(null, expected: false, expectedReads: 0);
            Check(new Dictionary<string, IReadOnlyList<string>>
            {
                [declared] = [matchingMessage],
                [guard] = [unmatchedMessage]
            }, expected: false, expectedReads: 1);
            Check(new Dictionary<string, IReadOnlyList<string>>
            {
                [declared] = [matchingMessage],
                [guard] = [unmatchedMessage, matchingMessage]
            }, expected: true, expectedReads: 1);
            Check(new Dictionary<string, IReadOnlyList<string>>
            {
                [guard] = [matchingMessage, unmatchedMessage],
                [declared] = [matchingMessage]
            }, expected: true, expectedReads: 0);

            void Check(IReadOnlyDictionary<string, IReadOnlyList<string>>? messages, bool expected, int expectedReads)
            {
                landingReads = 0;
                Assert.Equal(expected, driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, identities, revisions, messages));
                Assert.Equal(expectedReads, landingReads);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("N.Candidate0.Fact0", true)]
    [InlineData("N.Unchanged.Fact0", false)]
    public async Task ChangedPathRead_DefersOffThreadAndMatchesSynchronousVerdict(string failure, bool expected)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = new ManualResetEventSlim();
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var batch = PrepareBackgroundRead(root, goal);
            var paths = Enumerable.Range(0, 1_999).Select(index => $"tests/P/Changed{index}.cs")
                .Append(FirstChangedPath).ToArray();
            var revisions = new RecoveryFailureSourceVerdictMemo.RevisionPair("candidate-1", "integration-1");
            var callingThread = Environment.CurrentManagedThreadId;
            var loaderThread = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                loaderThread = Environment.CurrentManagedThreadId;
                started.Set();
                release.Task.WaitAsync(ReadHangLimit).GetAwaiter().GetResult();
                return paths;
            });
            var synchronous = MakeDriver(executionDirectory: root, getLandingFileScopes: _ => paths);
            var synchronousVerdict = synchronous.EveryFailingTestIsInsideCandidateChanges(goal, batch, [failure], revisions);
            Assert.Equal(expected, synchronousVerdict);

            Assert.Null(driver.TryEveryFailingTestIsInsideCandidateChanges(goal, batch, [failure], revisions));
            Assert.True(started.Wait(ReadHangLimit), "The background changed-path loader did not start.");
            Assert.NotEqual(callingThread, loaderThread);
            var read = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));

            var red = CandidateRedFindingEvidence(batch.Request, revisions.Candidate, failure);
            var candidateArm = red.Arms!.Where(arm => arm.Arm == FindingEvidenceArm.Candidate).ToArray();
            var evidence = red with { Arms = candidateArm };
            Assert.False(driver.TryResolveMissingBaseline(goal, goal.Tasks.Single(), ConductorAutonomyPolicy.Permissive,
                batch, revisions.Candidate, "round", new("round", "batch", []), evidence,
                candidateArm.Select(ConductorDriver.CreateFindingEvidenceArmReceipt).ToArray(),
                out _, out _, out _, out var decision, revisions: revisions));
            Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, decision.Kind);
            Assert.False(driver.HasFailureSourceVerdictForTests(goal.Id));

            release.SetResult();
            await read.WaitAsync(ReadHangLimit);
            Assert.Equal(synchronousVerdict,
                driver.TryEveryFailingTestIsInsideCandidateChanges(goal, batch, [failure], revisions));
            Assert.True(driver.HasFailureSourceVerdictForTests(goal.Id));
        }
        finally
        {
            release.TrySetResult();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedPathRead_SharesOneReadPerPairAndDiscardsSupersededWork()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var batch = PrepareBackgroundRead(root, goal);
            var first = new RecoveryFailureSourceVerdictMemo.RevisionPair("candidate-1", "integration-1");
            var second = first with { Candidate = "candidate-2" };
            var current = first;
            var reads = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                switch (Interlocked.Increment(ref reads))
                {
                    case 1:
                        firstStarted.SetResult();
                        releaseFirst.Task.WaitAsync(ReadHangLimit).GetAwaiter().GetResult();
                        return [FirstChangedPath];
                    case 2:
                        secondStarted.SetResult();
                        releaseSecond.Task.WaitAsync(ReadHangLimit).GetAwaiter().GetResult();
                        return [SecondChangedPath];
                    default:
                        throw new InvalidOperationException("The same revision pair started another changed-path read.");
                }
            });
            driver.RecoveryCandidateRevision = _ => current.Candidate;
            driver.PreTesterMainRevision = _ => current.IntegrationTip;

            bool? Check(string failure = "N.Candidate0.Fact0") =>
                driver.TryEveryFailingTestIsInsideCandidateChanges(goal, batch, [failure], current);

            Assert.Null(Check());
            await firstStarted.Task.WaitAsync(ReadHangLimit);
            var firstRead = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.Null(Check());
            Assert.Same(firstRead, driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.Equal(1, Volatile.Read(ref reads));

            current = second;
            Assert.Null(Check());
            await secondStarted.Task.WaitAsync(ReadHangLimit);
            var secondRead = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.NotSame(firstRead, secondRead);

            releaseFirst.SetResult();
            await firstRead.WaitAsync(ReadHangLimit);
            Assert.Null(Check());
            Assert.Same(secondRead, driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.False(driver.HasFailureSourceVerdictForTests(goal.Id));

            releaseSecond.SetResult();
            await secondRead.WaitAsync(ReadHangLimit);
            Assert.False(Check());
            Assert.False(Check("N.Candidate0.Fact1"));
            Assert.Same(secondRead, driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.Equal(2, Volatile.Read(ref reads));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeclarationRead_LargePairParsesOffThreadAndReusesDeclarations()
    {
        const int fileCount = 512;
        const int methodsPerFile = 240;
        const string otherProject = "tests/Q/Q.csproj";
        var root = ConductorDriverTests.CreateTempDirectory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = new ManualResetEventSlim();
        Task? read = null;
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var worktree = GoalWorktreeLayout.WorktreePath(root, goal.Id);
            Directory.CreateDirectory(Path.Combine(root, "tests/P"));
            Directory.CreateDirectory(Path.Combine(worktree, "tests/P"));
            Directory.CreateDirectory(Path.Combine(worktree, "tests/Q"));
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
            Assert.Equal(worktree, GoalWorktreeLayout.TryResolve(root, goal.Id));

            var changedPaths = Enumerable.Range(0, fileCount - 1).Select(index => $"tests/P/Test{index}.cs")
                .Append("tests/Q/Test511.cs").ToArray();
            var fixtureFiles = new List<string>();
            for (var index = 0; index < changedPaths.Length; index++)
            {
                var path = Path.Combine(worktree, changedPaths[index]);
                File.WriteAllText(path, Source(index, $"Candidate{index}", methodsPerFile));
                fixtureFiles.Add(Path.GetFullPath(path));
            }
            var rootFile = Path.GetFullPath(Path.Combine(root, FirstChangedPath));
            File.WriteAllText(rootFile, Source(0, "RootOnly", methodsPerFile));
            fixtureFiles.Add(rootFile);
            Assert.Equal(fileCount, changedPaths.Length);
            Assert.All(fixtureFiles, path => Assert.InRange(new FileInfo(path).Length, 16L * 1024, 32L * 1024));

            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection",
                new FindingEvidenceRequest([new(Project, "Candidate0")]), [], []);
            var otherBatch = batch with { TypedRequest = new FindingEvidenceRequest([new(otherProject, "Candidate511")]) };
            var revisions = new RecoveryFailureSourceVerdictMemo.RevisionPair("candidate-1", "integration-1");
            var opens = new ConcurrentQueue<(string Path, int Thread)>();
            var requests = new ConcurrentQueue<(string Checkout, int Thread, AcceptanceTestSourceResolver.Request Request)>();
            var changedPathReads = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                Interlocked.Increment(ref changedPathReads);
                started.Set();
                release.Task.WaitAsync(ReadHangLimit).GetAwaiter().GetResult();
                return changedPaths;
            });
            driver.FindingFailureSources = checkout =>
            {
                var request = new AcceptanceTestSourceResolver.Request(checkout, read: path =>
                {
                    // Request.ReadFreshSource parses synchronously on this callback's thread.
                    opens.Enqueue((path, Environment.CurrentManagedThreadId));
                    return File.ReadAllText(path);
                });
                requests.Enqueue((checkout, Environment.CurrentManagedThreadId, request));
                return request;
            };

            bool? Check(FindingEvidenceBatch selection, params string[] failures) =>
                driver.TryEveryFailingTestIsInsideCandidateChanges(goal, selection, failures, revisions);

            var callingThread = Environment.CurrentManagedThreadId;
            Assert.Null(Check(batch, "N.Candidate0.Fact0", "N.RootOnly.Fact0"));
            read = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.True(started.Wait(ReadHangLimit), "The background changed-path loader did not start.");
            Assert.False(driver.HasFailureSourceVerdictForTests(goal.Id));

            // The synchronous loader holds its worker thread through the source read and parse.
            release.SetResult();
            await read.WaitAsync(ReadHangLimit);
            var opensBeforeVerdicts = opens.Count;
            Assert.True(Check(batch, "N.Candidate0.Fact0", "N.RootOnly.Fact0"));
            Assert.False(Check(batch, "N.Candidate511.Fact0"));
            Assert.True(Check(otherBatch, "N.Candidate511.Fact0"));
            Assert.Equal(opensBeforeVerdicts, opens.Count);
            Assert.Equal(1, Volatile.Read(ref changedPathReads));

            Assert.Equal(fixtureFiles.Order(StringComparer.Ordinal), opens.Select(open => open.Path).Order(StringComparer.Ordinal));
            Assert.All(opens, open => Assert.NotEqual(callingThread, open.Thread));
            Assert.Collection(requests,
                request => CheckRequest(request, root, 1),
                request => CheckRequest(request, worktree, fileCount));

            void CheckRequest((string Checkout, int Thread, AcceptanceTestSourceResolver.Request Request) request,
                string checkout, int expectedParses)
            {
                Assert.Equal(checkout, request.Checkout);
                Assert.NotEqual(callingThread, request.Thread);
                Assert.Equal(expectedParses, request.Request.ReadCount);
            }
        }
        finally
        {
            release.TrySetResult();
            if (read is not null)
                await Task.WhenAny(read).WaitAsync(ReadHangLimit);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeclarationRead_RevisionMovesDuringSourceRead_DiscardsOldPair()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        var firstOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? read = null;
        try
        {
            var goal = CreateGoal("aaaaaaaa");
            var batch = PrepareBackgroundRead(root, goal);
            var first = new RecoveryFailureSourceVerdictMemo.RevisionPair("candidate-1", "integration-1");
            var second = first with { Candidate = "candidate-2" };
            var current = first;
            var changedPathReads = 0;
            var sourceOpens = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
                Interlocked.Increment(ref changedPathReads) == 1 ? [FirstChangedPath] : [SecondChangedPath]);
            driver.RecoveryCandidateRevision = _ => current.Candidate;
            driver.PreTesterMainRevision = _ => current.IntegrationTip;
            driver.FindingFailureSources = checkout => new(checkout, read: path =>
            {
                if (Interlocked.Increment(ref sourceOpens) == 1)
                {
                    firstOpen.SetResult();
                    release.Task.WaitAsync(ReadHangLimit).GetAwaiter().GetResult();
                }
                return File.ReadAllText(path);
            });

            bool? Check(RecoveryFailureSourceVerdictMemo.RevisionPair pair) =>
                driver.TryEveryFailingTestIsInsideCandidateChanges(goal, batch, ["N.Candidate0.Fact0"], pair);

            Assert.Null(Check(first));
            var oldRead = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));
            read = oldRead;
            Assert.Same(firstOpen.Task, await Task.WhenAny(firstOpen.Task, oldRead).WaitAsync(ReadHangLimit));
            Assert.False(oldRead.IsCompleted);
            Assert.False(driver.HasFailureSourceVerdictForTests(goal.Id));

            current = second;
            release.SetResult();
            await oldRead.WaitAsync(ReadHangLimit);
            Assert.Null(Check(first));
            Assert.False(driver.HasFailureSourceVerdictForTests(goal.Id));
            Assert.Null(driver.FailureSourceChangedPathReadForTests(goal.Id));

            Assert.Null(Check(second));
            read = Assert.IsAssignableFrom<Task>(driver.FailureSourceChangedPathReadForTests(goal.Id));
            Assert.NotSame(oldRead, read);
            await read.WaitAsync(ReadHangLimit);
            Assert.False(Check(second));
            Assert.True(driver.HasFailureSourceVerdictForTests(goal.Id));
            Assert.Equal(2, Volatile.Read(ref changedPathReads));
            Assert.Equal(2, Volatile.Read(ref sourceOpens));
        }
        finally
        {
            release.TrySetResult();
            if (read is not null)
                await Task.WhenAny(read).WaitAsync(ReadHangLimit);
            Directory.Delete(root, recursive: true);
        }
    }

    private static FindingEvidenceBatch PrepareBackgroundRead(string root, Goal goal)
    {
        var worktree = GoalWorktreeLayout.WorktreePath(root, goal.Id);
        Directory.CreateDirectory(Path.Combine(worktree, "tests/P"));
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
        File.WriteAllText(Path.Combine(worktree, FirstChangedPath), Source(0, "Candidate0"));
        File.WriteAllText(Path.Combine(worktree, SecondChangedPath), Source(1, "Unrelated1"));
        return new("failure-source", "synthetic selection",
            new FindingEvidenceRequest([new(Project, "Candidate0")]), [], []);
    }

    private static Goal CreateGoal(string id) =>
        new(new GoalId(id), "Attribute synthetic candidate failures",
            [new TaskSpec(TaskId.New(), "Change synthetic tests", AgentRole.Developer)]);

    private static string Source(int index, string name) => Source(index, name, MethodsPerFile);

    private static string Source(int index, string name, int methodsPerFile)
    {
        var methods = string.Join('\n', Enumerable.Range(0, methodsPerFile)
            .Select(n => $"    [Fact] public void Fact{n}() {{ var actual = {n} + {index}; Assert.Equal({n + index}, actual); }}"));
        return $"namespace N;\npublic sealed class {name}\n{{\n{methods}\n}}\n";
    }
}
