using Mcg.AgentOrchestrator.App.Orchestration;
using Repository = ActivationFailedMainRevertTests.Repository;

public sealed class ActivationFailedMainRevertSupervisorTests
{
    [Theory]
    [InlineData("adopted")]
    [InlineData("restored")]
    [InlineData("suppressed")]
    [InlineData("failed-both")]
    public void OtherStatusesSkipCompensation(string status)
    {
        using var repo = new Repository();
        var compensationCalls = 0;
        var supervisor = repo.Supervisor(revert: (_, _, _) =>
        {
            compensationCalls++;
            return new(ActivationFailedMainRevert.Outcome.Held, Reason: "Unexpected compensation");
        });

        supervisor.RecordActivation(status, 1, new(repo.Merge, "candidate", null, null),
            new(repo.FirstParent, "prior", null, null), null, "fixture");

        Assert.Equal(0, compensationCalls);
        Assert.Equal(repo.Merge, repo.Tip);
        Assert.Equal(status, Assert.Single(repo.Events.Entries).Status);
        Assert.StartsWith($"ACTIVATION_{status.ToUpperInvariant().Replace('-', '_')} ", Assert.Single(repo.Lines));
    }

    [Fact]
    public async Task ThrowingCompensationPreservesActivation()
    {
        using var repo = new Repository();
        var compensationCalls = new List<string>();
        var pushCalls = 0;
        repo.SetPushPolicy(true);

        await RunFailedSuccessor(repo, revert: (_, _, failed) =>
        {
            compensationCalls.Add(failed);
            throw new InvalidOperationException("Injected compensation error");
        }, push: (_, _, _) => { pushCalls++; return true; });

        Assert.Equal(repo.Merge, Assert.Single(compensationCalls));
        Assert.Equal(0, pushCalls);
        Assert.Equal(repo.Merge, repo.Tip);
        Assert.Contains("compensation failed (InvalidOperationException)", repo.HeldEvent(repo.Merge), StringComparison.Ordinal);
    }

    [Fact]
    public void RevertedActivationEventIncludesGoalAndEveryReusableCommit()
    {
        using var repo = new Repository();
        var commits = repo.LandGoalWithMerge("2f3771a0");
        var failed = repo.Tip;

        repo.RecordReverted(repo.Supervisor(), failed);

        Assert.NotEqual(failed, repo.Tip);
        Assert.Equal($"ACTIVATION_MAIN_REVERTED failedCommit={failed} revertCommit={repo.Tip} " +
            $"goal=2f3771a0 reusableCommits={string.Join(',', commits)}",
            Assert.Single(repo.Lines, line => line.StartsWith("ACTIVATION_MAIN_REVERT", StringComparison.Ordinal)));
    }

    [Fact]
    public void RevertedActivationWithoutGoalEmitsLegacyEvent()
    {
        using var repo = new Repository("Merge branch 'feature/no-goal'");

        repo.RecordReverted(repo.Supervisor());

        Assert.NotEqual(repo.Merge, repo.Tip);
        Assert.Equal($"ACTIVATION_MAIN_REVERTED failedCommit={repo.Merge} revertCommit={repo.Tip}",
            Assert.Single(repo.Lines, line => line.StartsWith("ACTIVATION_MAIN_REVERT", StringComparison.Ordinal)));
    }

    [Fact]
    public void HeldActivationEventOmitsGoalAndReusableCommits()
    {
        using var repo = new Repository();
        var supervisor = repo.Supervisor(revert: (_, _, _) => new(ActivationFailedMainRevert.Outcome.Held,
            Reason: "fixture hold", RevertedGoalPrefix: "91849616", ReusableCommits: [repo.GoalCommit]));

        repo.RecordReverted(supervisor);

        Assert.Equal(repo.Merge, repo.Tip);
        Assert.Equal($"ACTIVATION_MAIN_REVERT_HELD failedCommit={repo.Merge} reason=fixture hold",
            Assert.Single(repo.Lines, line => line.StartsWith("ACTIVATION_MAIN_REVERT", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void PushUsesLocalOutcomeAndConfiguredPolicy(bool enabled, bool eligible)
    {
        using var repo = new Repository();
        repo.SetPushPolicy(enabled);
        var pushed = new List<(string Root, string Commit, string Branch)>();
        var supervisor = repo.Supervisor(push: (root, commit, branch) =>
        {
            pushed.Add((root, commit, branch));
            return true;
        });

        repo.RecordReverted(supervisor, eligible ? repo.Merge : repo.FirstParent);

        if (eligible)
        {
            Assert.NotEqual(repo.Merge, repo.Tip);
            Assert.Contains($"ACTIVATION_MAIN_REVERTED failedCommit={repo.Merge} revertCommit={repo.Tip} " +
                $"goal=91849616 reusableCommits={repo.GoalCommit}", repo.Lines);
        }
        else
        {
            Assert.Equal(repo.Merge, repo.Tip);
            Assert.Contains("not a two-parent merge", repo.HeldEvent(repo.FirstParent), StringComparison.Ordinal);
        }

        if (enabled && eligible)
            Assert.Equal((repo.Root, repo.Tip, Repository.Branch), Assert.Single(pushed));
        else
            Assert.Empty(pushed);
    }

    [Theory]
    [InlineData("false", "push-failed")]
    [InlineData("exception", nameof(InvalidOperationException))]
    [InlineData("cancellation", nameof(OperationCanceledException))]
    public async Task PushFailurePreservesRestore(string failure, string reason)
    {
        using var repo = new Repository();
        repo.SetPushPolicy(true);
        var pushed = new List<(string Root, string Commit, string Branch)>();

        await RunFailedSuccessor(repo, push: (root, commit, branch) =>
        {
            pushed.Add((root, commit, branch));
            return failure switch
            {
                "exception" => throw new InvalidOperationException("Injected push error"),
                "cancellation" => throw new OperationCanceledException("Injected push cancellation"),
                _ => false
            };
        });

        AssertLocalRevert(repo, pushed);
        Assert.Equal($"REVERT_PUSH_HELD source=activation failedCommit={repo.Merge} " +
            $"commit={repo.Tip} branch={Repository.Branch} reason={reason}",
            Assert.Single(repo.Lines, line => line.StartsWith("REVERT_PUSH_HELD ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ThrowingOutcomeSinkPreservesPushAndRestore()
    {
        using var repo = new Repository();
        repo.SetPushPolicy(true);
        var pushed = new List<(string Root, string Commit, string Branch)>();

        await RunFailedSuccessor(repo, push: (root, commit, branch) =>
        {
            pushed.Add((root, commit, branch));
            return true;
        }, afterConductEvent: line =>
        {
            if (line.StartsWith("ACTIVATION_MAIN_REVERTED ", StringComparison.Ordinal))
                throw new InvalidOperationException("Injected outcome sink error");
        });

        AssertLocalRevert(repo, pushed);
    }

    private static void AssertLocalRevert(Repository repo, List<(string Root, string Commit, string Branch)> pushed)
    {
        var tip = repo.Tip;
        Assert.NotEqual(repo.Merge, tip);
        Assert.Equal(repo.Merge, repo.Git("rev-parse", tip + "^"));
        Assert.Equal((repo.Root, tip, Repository.Branch), Assert.Single(pushed));
        Assert.Equal($"ACTIVATION_MAIN_REVERTED failedCommit={repo.Merge} revertCommit={tip} " +
            $"goal=91849616 reusableCommits={repo.GoalCommit}",
            Assert.Single(repo.Lines, line => line.StartsWith("ACTIVATION_MAIN_REVERT", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("exit")]
    [InlineData("short")]
    [InlineData("repeat")]
    [InlineData("drain")]
    [InlineData("early-drain")]
    public async Task TickStallOrdersDecisionBeforeCompensationOrRelaunch(string scenario)
    {
        using var repo = new Repository();
        using var priorLease = new MemoryStream();
        using var candidateLease = new MemoryStream();
        using var repeatLease = new MemoryStream();
        var builds = new Queue<ConductorPreparedSuccessor>([
            Build(repo, "retained", repo.FirstParent, priorLease),
            Build(repo, "candidate", repo.Merge, candidateLease),
            Build(repo, "repeat", repo.Merge, repeatLease)]);
        var clock = new RecordingTimeProvider();
        var host = new StallHost(repo, scenario);
        var supervisor = new ConductorContinuitySupervisor(host, repo.Events, timeProvider: clock,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            stageSuccessor: _ => builds.Dequeue(), activationHealthyTicks: 3,
            activationStallTimeout: TimeSpan.FromMinutes(10), tickStallBudget: TimeSpan.FromHours(1),
            tickStallDelay: (_, token) => Task.Delay(Timeout.Infinite, token),
            activationDelay: (duration, token) =>
            {
                if (host.WaitingForDrain)
                    return Task.Delay(Timeout.Infinite, token);
                clock.Advance(duration);
                return Task.CompletedTask;
            },
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"),
            raiseActivationAttention: body => repo.Lines.Add("attention " + body),
            appendConductEvent: (_, _, line) =>
            {
                repo.Lines.Add(line);
                if (line.StartsWith("ACTIVATION_ATTRIBUTION_RELAUNCH_", StringComparison.Ordinal))
                    host.Relaunch.TrySetResult();
            })
        {
            ActivationRevertWorkspaceFactory = () => repo.Workspace,
            AttributionAdmissionChanged = held => repo.Lines.Add(held ? "engaged" : "released"),
            RequestAttributionRelaunch = host.UsesDrain ? null : target => repo.Lines.Add("request " + target),
            RevertFailedActivation = (_, _, failed) =>
            {
                repo.Lines.Add("compensate " + failed);
                return new(ActivationFailedMainRevert.Outcome.Held, Reason: "fixture");
            }
        };

        var exit = await supervisor.RunAsync(["conduct", "--loop"], repo.Root,
            Path.Combine(repo.Sandbox, "supervision"), "default", "default")
            .WaitAsync(TestContext.Current.CancellationToken);
        var decision = Assert.Single(repo.Events.Entries, e => e.Operation == "activation-attribution");
        var attention = repo.Lines.FindIndex(line => line.StartsWith("attention ", StringComparison.Ordinal));
        var revert = repo.Lines.IndexOf("compensate " + repo.Merge);
        var release = repo.Lines.IndexOf("released");
        var recorded = repo.Lines.IndexOf(decision.Detail);
        Assert.True(host.HeldAtRestore);
        Assert.True(repo.Lines.IndexOf("engaged") >= 0 && repo.Lines.IndexOf("engaged") < recorded);
        Assert.True(recorded < release);
        Assert.Single(repo.Lines, line => line == "engaged");
        Assert.Single(repo.Lines, line => line == "compensate " + repo.Merge);
        Assert.Contains("elapsed_ms=700000", decision.Detail, StringComparison.Ordinal);
        Assert.False(File.Exists(ActivationAttributionStore.HoldPath(repo.Workspace.OrchestratorDirectory)));
        if (scenario == "repeat" || host.UsesDrain)
        {
            Assert.Equal("state-driven", decision.Status);
            var evidence = repo.Lines[attention]["attention ".Length..];
            Assert.EndsWith(evidence, decision.Detail, StringComparison.Ordinal);
            Assert.Contains("dominant=per-goal-walk", evidence, StringComparison.Ordinal);
            Assert.Contains("goals=12345678,abcdef01", evidence, StringComparison.Ordinal);
            Assert.Contains("elapsed_ms=700000", evidence, StringComparison.Ordinal);
            Assert.Contains("elapsed_ms=594853", evidence, StringComparison.Ordinal);
            Assert.False(File.Exists(ConductorDrainSignal.PathFor(repo.Workspace.ConductorStopFilePath)));
            var request = host.UsesDrain
                ? Assert.Single(repo.Lines, line => line.StartsWith("ACTIVATION_ATTRIBUTION_RELAUNCH_SCHEDULED ", StringComparison.Ordinal))
                : Assert.Single(repo.Lines, line => line.StartsWith("request ", StringComparison.Ordinal));
            if (scenario == "repeat") Assert.Equal("request " + repo.Merge, request);
            Assert.True(recorded < attention && attention < release && release < repo.Lines.IndexOf(request));
            Assert.Contains(repo.Lines, line => line.StartsWith("ACTIVATION_ATTRIBUTION_RELAUNCH_SCHEDULED ",
                StringComparison.Ordinal) && line.Contains(repo.Merge, StringComparison.Ordinal));
            Assert.Equal(2, repo.Events.Entries.Count(e => e.Operation == "activation" && e.Status == "reverted"));
            Assert.True(revert > repo.Lines.IndexOf(request) && host.CompensatedBeforeSecondRestore);
            Assert.Equal(0, exit);
        }
        else
        {
            Assert.Equal("candidate-driven", decision.Status);
            Assert.True(recorded < revert && revert < release);
            if (scenario == "short")
            {
                Assert.Contains("elapsed_ms=300", decision.Detail, StringComparison.Ordinal);
                Assert.Equal(0, exit);
            }
            else
            {
                Assert.Contains("restored=unavailable", decision.Detail, StringComparison.Ordinal);
                Assert.True(release < attention);
                Assert.Contains("Failed restoration", repo.Lines[attention], StringComparison.Ordinal);
                Assert.Contains(repo.Events.Entries, e => e.Operation == "activation" && e.Status == "failed-both");
                Assert.Equal(1, exit);
            }
        }
    }

    private sealed class StallHost(Repository repo, string scenario) : IConductorSupervisorProcessHost
    {
        internal TaskCompletionSource Relaunch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _launch;
        internal bool UsesDrain => scenario is "drain" or "early-drain";
        internal bool WaitingForDrain => UsesDrain && _launch == 4 && Relaunch.Task.IsCompleted;
        internal bool HeldAtRestore { get; private set; }
        internal bool CompensatedBeforeSecondRestore { get; private set; }

        public async Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            var launch = _launch++;
            var drained = launch == 3 && UsesDrain;
            var ticks = drained && scenario == "early-drain" ? 1 : 3;
            if (launch == 3)
            {
                Assert.DoesNotContain(request.Arguments, argument =>
                    argument.StartsWith("--max-duration", StringComparison.OrdinalIgnoreCase));
                var hold = new ConductorAcceptanceAdmissionHold(repo.Workspace.OrchestratorDirectory,
                    () => DateTimeOffset.UnixEpoch, repo.Lines.Add, () => 0, 1);
                HeldAtRestore = hold.Suppress(false, false) && hold.SuppressDrainAdmission(false, true) &&
                    repo.Lines.Exists(line => line.StartsWith("ACTIVATION_REVERTED ", StringComparison.Ordinal)) &&
                    !repo.Lines.Contains("compensate " + repo.Merge);
            }
            if (launch == 5) CompensatedBeforeSecondRestore = repo.Lines.Contains("compensate " + repo.Merge);
            if (launch > 0)
            {
                var emit = request.OnStandardOutputLine!;
                emit("LOOP_READY lock=acquired");
                emit("LOOP_START tick=0");
                if (launch == 3 && scenario == "exit") return new(3, 103);
                if (launch is 2 or 4 || (launch == 3 && scenario == "deadline"))
                {
                    if (launch != 3) Tick(1, 700000);
                    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = cancellationToken.Register(() => stopped.TrySetResult());
                    await stopped.Task;
                    return new(-1, 100 + launch);
                }
                Tick(1, scenario == "short" ? 300 : 594853);
                if (ticks == 3)
                {
                    Tick(2, 50);
                    Tick(3, 60);
                }

                void Tick(int tick, int walk)
                {
                    emit($"PHASE_TIMING tick={tick} phase=sweep elapsed_ms=100");
                    emit($"PHASE_TIMING tick={tick} phase=per-goal-walk elapsed_ms={walk} goals=2 slowest=abcdef01:50ms:held walk_steps=walk-policy:2:50:1");
                    emit("GOAL goal=12345678 result=held");
                    emit("GOAL goal=abcdef01 result=held");
                    emit($"TICK_END tick={tick} advanced=0 held=2 escalated=0 done=0 ts=2027-01-01T00:00:00Z");
                    emit($"TICK_END tick={tick} activation=true ts=2027-01-01T00:00:01Z");
                }
            }
            if (drained)
            {
                await Relaunch.Task.WaitAsync(cancellationToken);
                var path = ConductorDrainSignal.PathFor(repo.Workspace.ConductorStopFilePath);
                var signal = new ConductorDrainSignal(path, TimeProvider.System, ignoreInitial: false);
                Assert.True(signal.Observe());
            }
            var restart = launch < 2 || (launch == 3 && scenario == "repeat");
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                new(drained ? ConductorDrainSignal.DrainedReason : restart ? "max-duration" : "stop-file",
                    ticks, 1, RestartRequested: restart));
            return new(0, 100 + launch);
        }
    }

    private static async Task RunFailedSuccessor(
        Repository repo,
        Func<string, string, string, ActivationFailedMainRevert.Result>? revert = null,
        Func<string, string, string, bool>? push = null,
        Action<string>? afterConductEvent = null)
    {
        using var priorLease = new MemoryStream();
        using var failedLease = new MemoryStream();
        var prior = Build(repo, "prior", repo.FirstParent, priorLease);
        var failed = Build(repo, "failed", repo.Merge, failedLease);
        var builds = new Queue<ConductorPreparedSuccessor>([prior, failed]);
        var host = new RestoreHost();
        var supervisor = new ConductorContinuitySupervisor(host, repo.Events,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)], stageSuccessor: _ => builds.Dequeue(),
            activationHealthyTicks: 3,
            activationDelay: (_, _) => throw new InvalidOperationException("No deadline should be needed."),
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"),
            appendConductEvent: (_, _, line) =>
            {
                repo.Lines.Add(line);
                afterConductEvent?.Invoke(line);
            })
        {
            ActivationRevertWorkspaceFactory = () => repo.Workspace,
            RevertFailedActivation = revert,
            PushActivationRevert = push
        };

        var result = await supervisor.RunAsync(["conduct", "--loop"], repo.Root,
            Path.Combine(repo.Sandbox, "supervision"), "default", "default")
            .WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result);
        Assert.Equal(4, host.Requests.Count);
        Assert.Equal(failed.AppDllPath, host.Requests[2].CommandPrefix![1]);
        Assert.Equal(prior.AppDllPath, host.Requests[3].CommandPrefix![1]);
        var activation = repo.Events.Entries.Where(evt => evt.Operation == "activation").ToArray();
        Assert.Collection(activation,
            evt => Assert.Equal("adopted", evt.Status),
            evt =>
            {
                Assert.Equal("reverted", evt.Status);
                Assert.Contains($"failedCommit={repo.Merge}", evt.Detail, StringComparison.Ordinal);
                Assert.Contains($"restoredCommit={repo.FirstParent}", evt.Detail, StringComparison.Ordinal);
            },
            evt => Assert.Equal("restored", evt.Status));
        Assert.Contains(repo.Lines, line => line.StartsWith("ACTIVATION_REVERTED ", StringComparison.Ordinal));
    }

    private static ConductorPreparedSuccessor Build(Repository repo, string name, string commit, IDisposable lease)
    {
        var directory = Path.Combine(repo.Sandbox, name);
        return new(directory, Path.Combine(directory, "Mcg.AgentOrchestrator.App.dll"), commit, commit,
            "LOOP_START selfCheck=true", lease);
    }

    private sealed class RestoreHost : IConductorSupervisorProcessHost
    {
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];

        public Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            var index = Requests.Count;
            Requests.Add(request);
            if (index > 0)
            {
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                var ticks = index == 2 ? 1 : 3;
                for (var tick = 1; tick <= ticks; tick++)
                    request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
            }

            if (index == 2)
                return Task.FromResult(new ConductorSupervisorProcessResult(-1, 102));

            var restoring = index == 3;
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                new(restoring ? "stop-file" : "max-duration", 3, 1, RestartRequested: !restoring));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 100 + index));
        }
    }
}
