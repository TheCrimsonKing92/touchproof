using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationScheduler.Decision;

// Parallel-safe: private repositories, databases and build storage.
public sealed class MainVerificationShardRunTests
{
    private const string Main = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Red = "Example.RedTests";
    private const string Green = "Example.GreenTests";
    private const string Other = "Example.OtherTests";
    private const string CheckName = "tests";
    private const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RedFirstShardPublishesHoldBeforeSecondShardStarts()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var root = workspace.ExecutionDirectory;
        Git(root, "init", "-b", "main");
        var directory = Directory.CreateDirectory(Path.Combine(root, Path.GetDirectoryName(Project)!)).FullName;
        File.WriteAllText(Path.Combine(root, Project), """<Project Sdk="Microsoft.NET.Sdk" />""");
        File.WriteAllText(Path.Combine(directory, "RedTests.cs"), """
            namespace Example;
            public sealed class RedTests
            {
                [Xunit.Fact]
                public void Runs() => Xunit.Assert.True(ShardDependency.IsReady);
            }
            """);
        var dependency = Path.Combine(directory, "ShardDependency.cs");
        File.WriteAllText(dependency, "namespace Example; internal static class ShardDependency { public static bool IsReady => true; }");
        Git(root, "add", "--", "tests");
        var lastPassed = Commit(root, "verified base");
        File.WriteAllText(dependency, "namespace Example; internal static class ShardDependency { public static bool IsReady => false; }");
        Git(root, "add", "--", Path.GetRelativePath(root, dependency));
        var landing = Commit(root, "land failing dependency change");
        var commit = Commit(root, "main tip");
        const string goal = "landing-goal";
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var store = new MainFullVerificationStore(workspace.RunEventStorePath);
        store.Write("completed", new(lastPassed, Now.AddHours(-1), 1, CompletedAt: Now.AddHours(-1),
            Result: new("passed")), Now.AddHours(-1));
        var landings = new SelectedExecutionBackstopStore(events);
        await landings.AppendLandingAsync(lastPassed, new(1, goal, landing, true) { SkippedClasses = [Red] }, Now);
        var ledger = new EscapedFailureLedger(events);
        var timeline = new ConcurrentQueue<string>();
        IReadOnlyList<EscapedFailureLedger.Entry>? missesAtSecondStart = null;
        using var coordinator = Create(workspace, store, commit, new(UnexpectedFullRun, ShardExecutions:
        [
            (previous, token) =>
            {
                Assert.Equal(lastPassed, previous);
                timeline.Enqueue("start:1");
                var result = MainFullVerificationRunner.ExecuteShard(new([Red], 1),
                    _ => Verification(root, false, Red), verification => MainFullVerificationRunner.ConcludeAndRecord(
                        verification, tests => MainFullVerificationRunner.Attribute(landings, tests, root, commit, previous),
                        (tests, _) =>
                        {
                            Assert.Equal(Red + ".Runs", Assert.Single(tests));
                            timeline.Enqueue("confirmation:1");
                            return tests.ToDictionary(test => test, test => new MainFullVerificationRerun(MainFullVerificationRerunStatus.Confirmed));
                        }, commit, landings, ledger, () => Now, line => throw new InvalidOperationException(line), token));
                timeline.Enqueue("completed:1");
                return result;
            },
            (_, _) =>
            {
                timeline.Enqueue("start:2");
                missesAtSecondStart = ledger.ReadEntriesAsync(goal).GetAwaiter().GetResult();
                return GreenShard(Green);
            }
        ]), timeline.Enqueue);

        var completed = await Finish(coordinator, store);

        var hold = $"{MainFullVerificationCoordinator.HoldEvent} commit={commit} test={Red}.Runs landing={landing} landingGoal={goal} revert=withheld reason=confirmed-by-rerun";
        Assert.Equal(new[] { "start:1", "confirmation:1", "completed:1", hold, "start:2" },
            timeline.Where(line => !line.StartsWith(MainFullVerificationCoordinator.Event + " ", StringComparison.Ordinal)));
        Assert.Equal(new EscapedFailureLedger.Entry(goal, Red + ".Runs", landing,
            MainFullVerificationEscapedFailureRecorder.MissId(commit), Now), Assert.Single(missesAtSecondStart!));
        Assert.Equal("failed", completed.Outcome);
        Assert.Equal(new MainFullVerificationFailure(Red + ".Runs", landing, goal), Assert.Single(completed.Failures!));
        Assert.Equal(new int?[] { 1, 2 }, completed.Shards!.Select(shard => shard.ShardOrdinal));
        Assert.All(completed.Shards!, shard => Assert.Equal(2, shard.ShardCount));
    }

    [Fact]
    public void ShardExecutesOnlyPlannedClasses()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var root = fixture.Workspace.ExecutionDirectory;
        var full = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = CheckName, Project = Project, Type = "dotnet-test", Runner = "mtp"
        };
        var prefiltered = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "secondary tests", Project = Project, Type = "dotnet-test", Runner = "mtp",
            Arguments = ["--filter", "FullyQualifiedName~OtherTests&Category!=HostIntegration"]
        };
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Off, root, changedFiles: null);
        var shard = new MainVerificationShard([Red, Green], 1);
        var result = MainFullVerificationRunner.ExecuteShard(shard, planned =>
        {
            var dispatch = session.RestrictToMainShard([full, prefiltered], [], planned);
            Assert.NotNull(dispatch);
            string[] available = [Red, Green, Other, Green + "Extended"];
            var executed = dispatch.Value.Checks.Select(check => AcceptanceLaneMembership.CreateClassMatcher(
                new(check.Name, AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(check.Arguments, [])!)))
                .SelectMany(includes => available.Where(includes)).ToArray();
            Assert.Equal(shard.Classes, executed);
            Assert.Null(session.ReadTreeReusedClasses(Project));
            return Verification(root, true, [.. executed, Green]);
        }, Interpret);

        Assert.Equal("passed", result.Outcome);
        Assert.Equal(shard.Classes.Count, result.ExecutedClassCount);
        Assert.Equal(shard.Classes.Order(StringComparer.Ordinal), result.ExecutedClasses!);
    }

    [Theory]
    [InlineData(true, "shard-scope-exceeded")]
    [InlineData(false, "shard-execution-unproven")]
    public void ShardRejectsMismatchedExecutionEvidence(bool outsideClass, string detail)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var executed = outsideClass ? Other : Green;
        var result = MainFullVerificationRunner.ExecuteShard(new([Red, Green], 1),
            _ => Verification(fixture.Workspace.ExecutionDirectory, true, executed),
            _ => throw new InvalidOperationException("Mismatched evidence must stop before confirmation."));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(detail, result.Detail);
        Assert.Equal(executed, Assert.Single(result.ExecutedClasses!));
    }

    [Theory]
    [InlineData(false, "shard-execution-unproven")]
    [InlineData(true, "verification-skipped")]
    public void IncompleteShardNamesTheOneMissingPlannedClass(bool skipped, string detail)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var verification = Verification(fixture.Workspace.ExecutionDirectory, true, Red, Other) with { Skipped = skipped };
        var result = MainFullVerificationRunner.ExecuteShard(new([Red, Green, Other], 1), _ => verification,
            _ => throw new InvalidOperationException("The shard is missing a planned class."));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(detail, result.Detail);
        Assert.Equal(Green, Assert.Single(result.MissingClasses!));
        Assert.Equal(1, result.MissingClassCount);
        Assert.Null(result.UnexpectedClasses);
        Assert.Equal(0, result.UnexpectedClassCount);
        Assert.Equal(new[] { Other, Red }, result.FullyPassingClasses!);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.False(json.RootElement.TryGetProperty(nameof(result.UnexpectedClasses), out _));
        Assert.Equal(0, json.RootElement.GetProperty(nameof(result.UnexpectedClassCount)).GetInt32());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(105)]
    public void IncompleteShardNamesOutsidePlanClassesAndCapsMissingClasses(int outsideCount)
    {
        static string[] ClassNames(string prefix, int count) => Enumerable.Range(0, count)
            .Select(index => FormattableString.Invariant($"Example.{prefix}{index:D3}")).ToArray();

        using var fixture = new ConductorVerbStartTests.Fixture();
        var missing = ClassNames("Missing", 105);
        var outside = ClassNames("Outside", outsideCount);
        var passing = ClassNames("Passing", 105);
        var result = MainFullVerificationRunner.ExecuteShard(new([.. Enumerable.Reverse(missing), .. Enumerable.Reverse(passing)], 1),
            _ => Verification(fixture.Workspace.ExecutionDirectory, true,
                [.. Enumerable.Reverse(outside), .. Enumerable.Reverse(passing)]),
            _ => throw new InvalidOperationException("The shard ran classes outside the plan."));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal("shard-scope-exceeded", result.Detail);
        Assert.Equal(missing.Take(100), result.MissingClasses!);
        Assert.Equal(missing.Length, result.MissingClassCount);
        Assert.Equal(outside.Take(100), result.UnexpectedClasses!);
        Assert.Equal(outsideCount, result.UnexpectedClassCount);
        Assert.Equal(passing, result.FullyPassingClasses!);
    }

    [Fact]
    public async Task GreenShardRecordsCoverageRedShardRecordsNone()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var store = CreateStore(workspace);
        using var coordinator = Create(workspace, store, Main, new(UnexpectedFullRun, ShardExecutions:
        [
            (_, _) => GreenShard(Green),
            (_, _) => new("failed", Failures: [new(Red + ".Runs")], Unconfirmed: [],
                ExecutedClasses: [Red, Other], ExecutedClassCount: 2)
        ]));

        var completed = await Finish(coordinator, store);

        Assert.Equal("failed", completed.Outcome);
        Assert.Equal(Green, Assert.Single(coordinator.CoveredClasses(Main)));
        Assert.Empty(coordinator.CoveredClasses(new string('b', 40)));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("interrupted")]
    public async Task UnfinishedShardStopsThePlanAndRetainsPriorCoverage(string outcome)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var store = CreateStore(workspace);
        var thirdStarts = 0;
        using var coordinator = Create(workspace, store, Main, new(UnexpectedFullRun, ShardExecutions:
        [
            (_, _) => GreenShard(Green),
            (_, _) => new(outcome, "fixture interrupted execution", ExecutedClasses: [Other], ExecutedClassCount: 1),
            (_, _) =>
            {
                thirdStarts++;
                return GreenShard(Red);
            }
        ]));

        var completed = await Finish(coordinator, store);

        Assert.Equal(outcome, completed.Outcome);
        Assert.Equal("fixture interrupted execution", completed.Detail);
        Assert.Equal(2, completed.Shards!.Count);
        Assert.Equal(0, thirdStarts);
        Assert.Equal(Green, Assert.Single(coordinator.CoveredClasses(Main)));
    }

    [Fact]
    public void ShardAndFullRunShareWorktreeRootAndPinnedAttempt()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace with { IntegrationBranch = "main" };
        var root = workspace.ExecutionDirectory;
        Git(root, "init", "-b", "main");
        var commit = Commit(root, "commit under verification");
        Assert.NotEqual(commit, Commit(root, "newer main"));
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory,
            "main", executionDirectory: root, buildStorageRoot: new(Path.Combine(root, "build-storage")));
        var verifier = new RecordingVerifier();
        var runner = new MainFullVerificationRunner(workspace, verifier, acceptance, new(events), new(events));
        var full = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(commit, CancellationToken.None));
        using (full.Lease)
            Assert.Equal("passed", full.Execute(null, CancellationToken.None).Outcome);
        var sharded = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(commit, CancellationToken.None, [new([Green], 1)]));
        using (sharded.Lease)
            Assert.Equal("passed", Assert.Single(sharded.ShardExecutions!)(null, CancellationToken.None).Outcome);

        Assert.Collection(verifier.Calls,
            fullCall => Assert.Null(fullCall.Classes),
            shardCall => Assert.Equal(Green, Assert.Single(shardCall.Classes!)));
        Assert.All(verifier.Calls, call =>
        {
            Assert.Equal("main-full-verification-worktrees", Path.GetFileName(Path.GetDirectoryName(call.Checkout)));
            Assert.Equal(commit, call.MainSha);
            Assert.Equal(commit, call.Head);
            Assert.Equal(MainFullVerificationRunner.RunId(commit), call.RunId);
            Assert.False(Directory.Exists(call.Checkout));
        });
        Assert.Equal(Path.GetDirectoryName(verifier.Calls[0].Checkout), Path.GetDirectoryName(verifier.Calls[1].Checkout));
        Assert.NotEqual(verifier.Calls[0].Checkout, verifier.Calls[1].Checkout);
    }

    [Fact]
    public async Task AllGreenPlanPublishesNoHoldAndFullRunUnchanged()
    {
        using var shardFixture = new ConductorVerbStartTests.Fixture();
        var store = CreateStore(shardFixture.Workspace);
        var lines = new List<string>();
        using var sharded = Create(shardFixture.Workspace, store, Main, new(UnexpectedFullRun, ShardExecutions:
            [(_, _) => GreenShard(Green), (_, _) => GreenShard(Other)]), lines.Add);

        var aggregate = await Finish(sharded, store);

        Assert.Equal("passed", aggregate.Outcome);
        Assert.Equal(2, aggregate.Shards!.Count);
        Assert.DoesNotContain(lines, line => line.StartsWith(MainFullVerificationCoordinator.HoldEvent + " ", StringComparison.Ordinal));
        Assert.False(store.Contains(Main, "hold-published"));

        using var fullFixture = new ConductorVerbStartTests.Fixture();
        var fullStore = CreateStore(fullFixture.Workspace);
        var fullCalls = 0;
        var expected = new MainFullVerificationResult("passed", ExecutedClassCount: 2);
        using var full = Create(fullFixture.Workspace, fullStore, Main, new((_, _) =>
        {
            fullCalls++;
            return expected;
        }));

        var completed = await Finish(full, fullStore);

        Assert.Equal(1, fullCalls);
        Assert.Equal(expected, completed);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(completed));
        Assert.All(new[] { "ShardOrdinal", "ShardCount", "ExecutedClasses", "Shards" },
            property => Assert.False(json.RootElement.TryGetProperty(property, out _)));
    }

    private static MainFullVerificationResult GreenShard(string name) =>
        new("passed", ExecutedClassCount: 1, ExecutedClasses: [name]);

    private static MainFullVerificationResult UnexpectedFullRun(string? previous, CancellationToken token) =>
        throw new InvalidOperationException("A supplied plan must use the shard executions.");

    private static MainFullVerificationStore CreateStore(OrchestratorWorkspace workspace)
    {
        _ = new SqliteRunEventStore(workspace.RunEventStorePath);
        return new(workspace.RunEventStorePath);
    }

    private static MainFullVerificationCoordinator Create(OrchestratorWorkspace workspace, MainFullVerificationStore store,
        string commit, MainFullVerificationRun run, Action<string>? progress = null) =>
        new(store, CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), 1, () => commit,
            (_, _) => run, () => Now, progress ?? (_ => { }));

    private static async Task<MainFullVerificationResult> Finish(MainFullVerificationCoordinator coordinator,
        MainFullVerificationStore store)
    {
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        var execution = Assert.IsAssignableFrom<Task>(coordinator.ActiveExecution);
        try { await execution.WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (TimeoutException ex) { throw new TimeoutException("Main verification execution did not complete.", ex); }
        coordinator.Poll();
        return Assert.IsType<MainFullVerificationResult>(store.Latest("completed")?.Result);
    }

    private static MainFullVerificationResult Interpret(AcceptanceVerificationResult verification) =>
        MainFullVerificationRunner.Interpret(verification,
            _ => throw new InvalidOperationException("The passing fixture must not attribute failures."));

    private static AcceptanceVerificationResult Verification(string root, bool passed, params string[] classes)
        => VerificationAt(Path.Combine(root, Guid.NewGuid().ToString("N")),
            MainFullVerificationRunner.RunId(Main), passed, classes);

    private static AcceptanceVerificationResult VerificationAt(string prefix, string id, bool passed, string[] classes)
    {
        var lanePlanPath = prefix + AcceptanceGateLanePlan.ArtifactSuffix;
        File.WriteAllText(lanePlanPath,
            new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, id, [CheckName], []).ToJson());
        var trx = prefix + ".trx";
        WriteClassOutcomesTrx(trx, classes.Select(name => (name, passed ? "Passed" : "Failed")));
        var exitCode = passed ? 0 : 1;
        return new(passed, false, exitCode, null,
            Checks: [new(CheckName, passed, exitCode, null, TestResultPaths: [trx])], TestResultPaths: [trx])
        {
            AttemptId = id, GateLanePlanPath = lanePlanPath, RequiredTestCheckNames = [CheckName]
        };
    }

    internal static void WriteClassOutcomesTrx(string path, IEnumerable<(string ClassName, string Outcome)> rows)
    {
        var tests = rows.ToArray();
        new XDocument(new XElement("TestRun",
            new XElement("TestDefinitions", tests.Select((test, index) => new XElement("UnitTest",
                new XAttribute("id", index), new XElement("TestMethod", new XAttribute("className", test.ClassName),
                    new XAttribute("name", "Runs"))))),
            new XElement("Results", tests.Select((test, index) => new XElement("UnitTestResult",
                new XAttribute("testId", index), new XAttribute("outcome", test.Outcome)))),
            new XElement("ResultSummary", new XElement("Counters", new XAttribute("total", tests.Length))))).Save(path);
    }

    private static string Commit(string root, string message)
    {
        Git(root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "--no-verify", "--no-gpg-sign", "-m", message);
        return Git(root, "rev-parse", "HEAD");
    }

    private static string Git(string root, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private sealed class RecordingVerifier : IGoalAcceptanceVerifier
    {
        internal List<(string Checkout, string RunId, string MainSha, string Head, IReadOnlySet<string>? Classes)> Calls { get; } = [];

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            var owner = (AcceptanceAttemptExecutionOwner)executionOwner;
            Calls.Add((worktreePath, owner.Identity.AttemptId, owner.Identity.MainSha,
                Git(worktreePath, "rev-parse", "HEAD"), owner.MainShardClasses));
            return Task.FromResult(VerificationAt(owner.ResultsPrefix, owner.Identity.AttemptId, true, [Green]));
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new InvalidOperationException("The passing fixture must not rerun.");
    }
}
