using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Census = Mcg.AgentOrchestrator.App.Orchestration.ActivationAdmissionRemoteVerificationCensus;

// Parallel-safe: each case owns its temporary state and clock.
public sealed class ActivationAdmissionRemoteVerificationCensusTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ManualRemoteLaneClock clock = new();
    private string Folder => Path.Combine(root, "main-verification-remote", "mv-test");
    private string Receipt => Path.Combine(Folder, Census.FileName);
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Xunit.Fact]
    public void OnlyAcceptedFreshObservationsCount()
    {
        var now = clock.GetUtcNow();
        var old = now.AddSeconds(-61);
        var record = new Census.Record(1, now.AddMinutes(-2), now, old, 60);
        void Check(Census.Record candidate, int expected)
        {
            Assert.True(Census.TryWrite(Folder, candidate));
            Assert.Equal(expected, Census.CountLive(root, now));
        }

        Check(record, 1);
        Check(record with { LastPollAt = old, HeartbeatAt = now }, 1);
        Check(record with { LastPollAt = now.AddSeconds(-60) }, 1);
        Check(record with { AcceptedAt = null }, 0);
        Check(record with { LastPollAt = old }, 0);
        Check(record with { LastPollAt = null, HeartbeatAt = null }, 0);
        Check(record with { Version = 2 }, 0);
        Check(record with { LeaseSeconds = 0 }, 0);
        Check(record with { HeartbeatAt = now.AddSeconds(1) }, 0);
        Check(record with { AcceptedAt = now }, 0);
        File.WriteAllText(Receipt, "{");
        Assert.Equal(0, Census.CountLive(root, now));

        Assert.True(Census.TryWrite(Folder, record));
        File.Copy(Receipt, Receipt + ".tmp");
        Assert.True(Census.TryWrite(Folder + "-other", record));
        using (File.Open(Receipt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, Census.CountLive(root, now));
        Assert.Equal(2, Census.CountLive(root, now));
    }

    [Xunit.Theory]
    [Xunit.InlineData("result")]
    [Xunit.InlineData("expired")]
    [Xunit.InlineData("cancel")]
    [Xunit.InlineData("refused")]
    public async Task RunnerOwnsRecordUntilExit(string exit)
    {
        var start = clock.GetUtcNow();
        var handle = new FakeRemoteLaneExecutor.Handle(start);
        var executor = new FakeRemoteLaneExecutor
        {
            Submit = (_, _) => Task.FromResult(exit == "refused"
                ? new RemoteLaneSubmission(null, "busy") : new RemoteLaneSubmission(handle))
        };
        var runner = new MainVerificationRemoteShardRunner(OrchestratorWorkspace.ForDirectory(root),
            new([new("worker", 60)], ["tests"], null), _ => executor, clock, TimeSpan.Zero);
        var request = new RemoteLaneRequest("worker", "mv-test", "goal", "lane", "project", "filter",
            "hash", "commit", "tree", "main", "manifest");
        using var cancellation = new CancellationTokenSource();
        var polls = 0;
        handle.OnPolled = () =>
        {
            Assert.Equal(1, Census.CountLive(root, clock.GetUtcNow()));
            var record = JsonSerializer.Deserialize<Census.Record>(File.ReadAllText(Receipt))!;
            Assert.Equal(start, record.AcceptedAt);
            Assert.Equal(60, record.LeaseSeconds);
            switch (++polls)
            {
                case 1:
                    Assert.Equal(start, record.LastPollAt);
                    clock.Advance(TimeSpan.FromSeconds(9));
                    handle.Heartbeat(clock.GetUtcNow());
                    break;
                case 2:
                    Assert.Equal(start, record.LastPollAt);
                    handle.Heartbeat(start);
                    clock.Advance(TimeSpan.FromSeconds(1));
                    break;
                case 3:
                    Assert.Equal(start.AddSeconds(10), record.LastPollAt);
                    Assert.Equal(start.AddSeconds(9), record.HeartbeatAt);
                    if (exit == "cancel") cancellation.Cancel();
                    else if (exit == "expired") clock.Advance(TimeSpan.FromSeconds(61));
                    else handle.Publish(new("worker", "lane", "hash", "commit", "tree", "main", "manifest", 0, []));
                    break;
                default:
                    Assert.Fail("Expected termination after the third poll.");
                    break;
            }
        };

        var task = runner.SubmitAndReadAsync(executor, 60, Path.Combine(Folder, "remote"), request,
            TimeSpan.FromMinutes(5), cancellation.Token);
        if (exit == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        else
        {
            var outcome = await task;
            Assert.Equal(exit switch
            {
                "refused" => "busy",
                "expired" => "lease-expired",
                _ => "remote-trx-incomplete"
            }, outcome.Reason);
        }
        Assert.Equal(exit == "refused" ? 0 : 3, polls);
        Assert.False(File.Exists(Receipt));
        Assert.Equal(0, Census.CountLive(root, clock.GetUtcNow()));
        if (exit == "refused") Assert.False(Directory.Exists(Folder));
        else Assert.True(handle.IsAbandoned);
    }

    [Xunit.Theory]
    [Xunit.InlineData("active")]
    [Xunit.InlineData("unaccepted")]
    [Xunit.InlineData("stale")]
    public void OnlyContinuedAcceptedActivityPreventsStall(string scenario)
    {
        var tracker = new ActivationAdmissionHealthTracker();
        var start = clock.GetUtcNow();
        for (var tick = 1; tick <= 15; tick++)
        {
            var now = clock.GetUtcNow();
            DateTimeOffset? accepted = scenario == "unaccepted" ? null : start.AddMinutes(-2);
            var poll = scenario == "stale" ? start.AddSeconds(-61) : now;
            Assert.True(Census.TryWrite(Folder, new(1, accepted, poll, null, 60)));
            var local = ActivationAdmissionPreparingAttemptCensus.Evaluate([], [], now,
                _ => SpawnTrackedProcessStatus.LiveMatch, []);
            var tally = Census.AddTo(local, root, now);
            Assert.Equal(0, tally.Live);
            Assert.Equal(scenario == "active" ? 1 : 0, tally.Preparing);
            var verdict = tracker.Observe(new(tick, false, 6, 1, tally.Live, PreparingAttempts: tally.Preparing), now);
            if (scenario == "active") Assert.Equal(ActivationAdmissionHealthState.Healthy, verdict.State);
            clock.Advance(TimeSpan.FromSeconds(20));
        }
        if (scenario != "active")
        {
            Assert.Equal(ActivationAdmissionHealthState.Tripped, tracker.Verdict.State);
            Assert.Equal(ConductorActivationRevertReason.AdmissionStalled, tracker.Verdict.Reason);
        }
    }
}
