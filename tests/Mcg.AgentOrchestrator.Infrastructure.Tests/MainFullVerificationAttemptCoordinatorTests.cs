using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationScheduler.Decision;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class MainFullVerificationAttemptCoordinatorTests
{
    private const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NextCommit = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string MissingResult = "child-exited-without-result";
    private const int ChildPid = 4242;
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DisposeLeavesLiveChildRunningAndNextCoordinatorRecordsItsResultOnce()
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        Assert.Null(scenario.Store.Latest("completed"));
        Assert.Empty(scenario.Stopped);
        Assert.DoesNotContain(scenario.Lines, line => line.Contains("result=interrupted", StringComparison.Ordinal));

        using var next = scenario.Create();
        next.Poll();
        Assert.Equal(claimed.RunId, next.ActiveRunId);
        scenario.Now = Start.AddHours(1);
        scenario.Tip = NextCommit;
        Assert.Equal(NotDue, next.Service(0, () => true));
        Assert.Equal(claimed.RunId, next.ActiveRunId);

        scenario.Publish(claimed, new("failed", "child-own-detail", Failures: [new("FailingTest")]));
        next.Poll();
        next.Poll();
        var result = scenario.AssertSingleCompletion("failed", "child-own-detail").Result!;
        Assert.Equal("FailingTest", Assert.Single(result.Failures!).Test);
        Assert.Null(next.ActiveRunId);
        Assert.Single(scenario.Launches);
        Assert.Empty(scenario.Stopped);
        Assert.Equal(0, scenario.InProcessExecutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChildWaitsForAdoptingConductorToPublishShardHold(bool deadlineExpires)
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose([new(["RedTests"], 1), new(["GreenTests"], 1)]);
        var (path, _) = Assert.Single(scenario.Launches);
        using var next = scenario.Create();
        using var deadline = new CancellationTokenSource();
        var secondStarted = false;
        var run = new MainFullVerificationRun((_, _) => throw new InvalidOperationException("Expected a shard run."),
            ShardExecutions:
            [
                (_, _) => new("failed", Failures: [new("RedTests.Fails")], Unconfirmed: []),
                (_, _) =>
                {
                    secondStarted = true;
                    Assert.Contains(scenario.Lines, line => line.StartsWith(
                        $"{MainFullVerificationCoordinator.HoldEvent} commit={Commit} test=RedTests.Fails ",
                        StringComparison.Ordinal));
                    return new("passed");
                }
            ]);

        var waits = 0;
        var result = MainFullVerificationAttemptCoordinator.ExecuteOwnedRun(path, claimed, run, scenario.Store,
            deadline.Token, () =>
            {
                Assert.Equal(1, ++waits);
                Assert.False(secondStarted);
                if (deadlineExpires)
                    deadline.Cancel();
                else
                    next.Poll();
            });

        Assert.Equal(1, waits);
        Assert.Equal(!deadlineExpires, secondStarted);
        if (deadlineExpires)
        {
            Assert.Equal("incomplete", result.Outcome);
            Assert.Equal("verification-timeout", result.Detail);
            Assert.Single(result.Shards!);
        }
        else
        {
            Assert.Equal("failed", result.Outcome);
            Assert.Equal(2, result.Shards!.Count);
            Assert.Equal(claimed.RunId, next.ActiveRunId);
        }
    }

    [Theory]
    [InlineData("start-time-reused")]
    [InlineData("command-line-changed")]
    public void RecycledPidAfterDisposeIsNeitherAdoptedNorStopped(string processState)
    {
        using var scenario = new Scenario();
        scenario.StartAndDispose();
        Assert.Null(scenario.Store.Latest("completed"));
        scenario.ChangeChild(processState);

        using var next = scenario.Create();
        next.Poll();
        next.Poll();
        Assert.Null(next.ActiveRunId);
        scenario.AssertSingleCompletion("interrupted", MissingResult);
        Assert.Equal(ChildPid, Assert.Single(scenario.Inspected));
        Assert.Empty(scenario.Stopped);
        Assert.Single(scenario.Launches);
    }

    [Theory]
    [InlineData("exited")]
    [InlineData("start-time-reused")]
    [InlineData("command-line-changed")]
    public void StartupBesideChildGoneWithoutResultRecordsInterruptedOnceAndReadmits(string processState)
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        scenario.ChangeChild(processState);
        scenario.Now = claimed.Deadline;

        using (var recovering = scenario.Create())
        {
            recovering.Poll();
            recovering.Poll();
            Assert.Null(recovering.ActiveRunId);
        }
        using var next = scenario.Create();
        next.Poll();
        scenario.AssertSingleCompletion("interrupted", MissingResult);
        Assert.Equal(ChildPid, Assert.Single(scenario.Inspected));
        Assert.Empty(scenario.Stopped);

        var (path, _) = Assert.Single(scenario.Launches);
        Assert.False(MainFullVerificationAttemptCoordinator.Publish(path, claimed, new("passed"), scenario.Now));
        scenario.Tip = NextCommit;
        Assert.Equal(Admit, next.Service(0, () => true));
        Assert.Equal(MainFullVerificationRunner.RunId(NextCommit), next.ActiveRunId);
        Assert.Equal(2, scenario.Launches.Count);
    }

    [Fact]
    public void StartupBesideChildPublishedResultRecordsItWithoutNewStart()
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        scenario.Now = Start.AddMinutes(15);
        scenario.Publish(claimed, new("passed-with-unconfirmed", "child-own-detail", Unconfirmed: ["UnconfirmedTest"]));
        var publishedAt = scenario.Now;
        scenario.ChangeChild("exited");
        scenario.Now = claimed.Deadline.AddHours(1);

        using var next = scenario.Create();
        Assert.Equal(NotDue, next.Service(0, () => true));
        next.Poll();
        var completed = scenario.AssertSingleCompletion("passed-with-unconfirmed", "child-own-detail");
        Assert.Equal("UnconfirmedTest", Assert.Single(completed.Result!.Unconfirmed!));
        Assert.Equal(publishedAt, completed.CompletedAt);
        Assert.Null(next.ActiveRunId);
        Assert.Single(scenario.Launches);
        Assert.Empty(scenario.Inspected);
        Assert.Empty(scenario.Stopped);
    }

    [Theory]
    [InlineData("run-id")]
    [InlineData("commit")]
    [InlineData("attempt")]
    [InlineData("unreadable")]
    public void MismatchedResultDocumentIsTreatedAsNoResult(string mismatch)
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        var result = new MainFullVerificationAttemptResult(
            mismatch == "run-id" ? "different-run" : claimed.RunId,
            mismatch == "commit" ? NextCommit : claimed.Commit,
            mismatch == "attempt" ? claimed.Attempt + 1 : claimed.Attempt,
            new("passed"), scenario.Now);
        AtomicFile.WriteAllText(claimed.ResultPath, mismatch == "unreadable" ? "{" : JsonSerializer.Serialize(result));
        scenario.ChangeChild("exited");

        using var next = scenario.Create();
        next.Poll();
        scenario.AssertSingleCompletion("interrupted", MissingResult);
        Assert.Equal(ChildPid, Assert.Single(scenario.Inspected));
        Assert.Single(scenario.Launches);
    }

    [Fact]
    public void AdoptedChildPastOriginalDeadlineIsRevalidatedStoppedAndCompletedOnce()
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        scenario.Now = claimed.Deadline.AddTicks(-1);
        using var next = scenario.Create();
        next.Poll();
        Assert.Equal(claimed.RunId, next.ActiveRunId);
        Assert.Empty(scenario.Stopped);

        scenario.Operations.Clear();
        scenario.Now = claimed.Deadline;
        next.Poll();
        next.Poll();
        Assert.Equal(new[] { "inspect", "descendants", "inspect", "stop" }, scenario.Operations);
        Assert.Equal(ChildPid, Assert.Single(scenario.Stopped));
        Assert.Null(next.ActiveRunId);
        scenario.AssertSingleCompletion("incomplete", "verification-timeout");
    }

    [Fact]
    public void ChildIdentityChangedDuringTimeoutTreeSnapshotIsNeverStopped()
    {
        using var scenario = new Scenario();
        var claimed = scenario.StartAndDispose();
        scenario.Now = claimed.Deadline;
        scenario.OnDescendants = () => scenario.ChangeChild("command-line-changed");

        using var next = scenario.Create();
        next.Poll();
        Assert.Equal(new[] { "inspect", "descendants", "inspect" }, scenario.Operations);
        Assert.Empty(scenario.Stopped);
        scenario.AssertSingleCompletion("interrupted", MissingResult);
    }

    [Fact]
    public void PendingClaimPastClaimWindowRecordsInterruptedAndFencesLateClaim()
    {
        using var scenario = new Scenario();
        using (var first = scenario.Create())
            Assert.Equal(Admit, first.Service(0, () => true));
        var (path, attempt) = Assert.Single(scenario.Launches);
        scenario.Now = attempt.ClaimDeadline.AddTicks(-1);
        using var next = scenario.Create();
        next.Poll();
        Assert.Equal(attempt.RunId, next.ActiveRunId);
        Assert.Null(scenario.Store.Latest("completed"));

        scenario.Now = attempt.ClaimDeadline;
        next.Poll();
        next.Poll();
        scenario.AssertSingleCompletion("interrupted", MissingResult);
        Assert.Null(next.ActiveRunId);
        Assert.Empty(scenario.Inspected);
        Assert.Empty(scenario.Stopped);
        Assert.Null(MainFullVerificationAttemptCoordinator.Claim(path, attempt.LaunchId, scenario.Owner,
            () => attempt.ClaimDeadline.AddTicks(-1)));
    }

    private sealed class Scenario : IDisposable
    {
        private readonly ConductorVerbStartTests.Fixture _fixture = new();
        private readonly ICollaborationItemStore _items;
        private ProcessInspectionRecord? _child;

        internal Scenario()
        {
            var workspace = _fixture.Workspace;
            _ = new SqliteRunEventStore(workspace.RunEventStorePath);
            Store = new(workspace.RunEventStorePath);
            _items = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            Owner = new(ChildPid, Start, Path.Combine(workspace.ExecutionDirectory, "dotnet.exe"));
        }

        internal DateTimeOffset Now { get; set; } = Start;
        internal string Tip { get; set; } = Commit;
        internal MainFullVerificationStore Store { get; }
        internal SpawnProcessIdentity Owner { get; }
        internal List<(string Path, MainFullVerificationAttempt Attempt)> Launches { get; } = [];
        internal List<string> Lines { get; } = [];
        internal List<int> Stopped { get; } = [];
        internal List<int> Inspected { get; } = [];
        internal List<string> Operations { get; } = [];
        internal Action? OnDescendants { get; set; }
        internal int InProcessExecutions { get; private set; }

        internal MainFullVerificationCoordinator Create(IReadOnlyList<MainVerificationShard>? plan = null) =>
            new(Store, _items, 3600, () => Tip,
                (_, _) => new((_, _) =>
                {
                    InProcessExecutions++;
                    return new("incomplete", "conductor-executed-verification");
                }),
                () => Now, Lines.Add,
                new MainFullVerificationAttemptCoordinator(_fixture.Workspace, () => Now, Launch, Inspect, Descendants, Stop),
                plan is null ? null : _ => plan);

        internal MainFullVerificationAttempt StartAndDispose(IReadOnlyList<MainVerificationShard>? plan = null)
        {
            using var coordinator = Create(plan);
            Assert.Equal(Admit, coordinator.Service(0, () => true));
            var (path, launch) = Assert.Single(Launches);
            var claimed = Assert.IsType<MainFullVerificationAttempt>(
                MainFullVerificationAttemptCoordinator.Claim(path, launch.LaunchId, Owner, () => Now));
            _child = new(ChildPid, 1, "dotnet", Owner.ImagePath, Owner.StartedAt,
                $"dotnet app.dll __main-full-verification-attempt \"{path}\" {launch.LaunchId:D}",
                ProcessInspectionStatus.Available);
            return claimed;
        }

        internal void ChangeChild(string processState)
        {
            var child = Assert.IsType<ProcessInspectionRecord>(_child);
            _child = processState switch
            {
                "exited" => null,
                "start-time-reused" => child with { StartedAt = Start.AddSeconds(1) },
                "command-line-changed" => child with { CommandLine = "dotnet app.dll __main-full-verification-attempt different-attempt.json" },
                _ => throw new ArgumentOutOfRangeException(nameof(processState))
            };
        }

        internal void Publish(MainFullVerificationAttempt claimed, MainFullVerificationResult result) =>
            Assert.True(MainFullVerificationAttemptCoordinator.Publish(Assert.Single(Launches).Path, claimed, result, Now));

        internal MainFullVerificationRecord AssertSingleCompletion(string outcome, string detail)
        {
            var admission = new MainFullVerificationRecord(Commit, Start, 3600);
            var completed = Assert.IsType<MainFullVerificationRecord>(Store.Read(admission, "completed"));
            Assert.Equal(outcome, completed.Result?.Outcome);
            Assert.Equal(detail, completed.Result?.Detail);
            Assert.Equal(Start, completed.StartedAt);
            Assert.NotNull(Store.Read(admission, "started"));
            Assert.Null(Store.Read(admission with { Attempt = 2 }, "started"));
            Assert.Null(Store.Read(admission with { Attempt = 2 }, "completed"));
            Assert.Single(Lines, line => line.StartsWith($"MAIN_FULL_VERIFICATION result={outcome} commit={Commit} ", StringComparison.Ordinal));
            Assert.Single(Lines, line => line.StartsWith($"MAIN_FULL_VERIFICATION result=started commit={Commit} ", StringComparison.Ordinal));
            return completed;
        }

        private int Launch(string path, Guid launchId)
        {
            var attempt = Assert.IsType<MainFullVerificationAttempt>(
                JsonSerializer.Deserialize<MainFullVerificationAttempt>(File.ReadAllBytes(path)));
            Assert.Equal(launchId, attempt.LaunchId);
            Assert.Equal(Tip, attempt.Commit);
            Assert.Equal(MainFullVerificationRunner.RunId(Tip), attempt.RunId);
            Assert.Equal(Path.Combine(Path.GetDirectoryName(path)!, "result.json"), attempt.ResultPath);
            Assert.Null(attempt.Owner);
            Launches.Add((path, attempt));
            return ChildPid;
        }

        private ProcessInspectionRecord? Inspect(int pid)
        {
            Operations.Add("inspect");
            Inspected.Add(pid);
            Assert.Equal(ChildPid, pid);
            return _child;
        }

        private IReadOnlyList<int> Descendants(int pid)
        {
            Operations.Add("descendants");
            Assert.Equal(ChildPid, pid);
            OnDescendants?.Invoke();
            return [];
        }

        private bool Stop(int pid)
        {
            Operations.Add("stop");
            Stopped.Add(pid);
            return true;
        }

        public void Dispose() => _fixture.Dispose();
    }
}
