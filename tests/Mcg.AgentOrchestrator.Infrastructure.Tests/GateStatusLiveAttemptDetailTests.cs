using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: console capture is AsyncLocal, each test owns its files and observation time.
public sealed class GateStatusLiveAttemptDetailTests : IDisposable
{
    private readonly string _root = CreateTempDirectory();
    private static readonly DateTimeOffset Now = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);
    private string Attempts => Path.Combine(_root, "acceptance-gate-attempts");

    [Fact]
    public void FreshTrainRunsWithEmptySlots()
    {
        SaveGroup("train-one");
        var runId = ConductorDriver.TrainGateRunIdentity(["alpha", "beta"]);
        WriteLane("first", "old", 700, runId);
        WriteLane("second", "unit tests", 30, runId);
        WriteLane("third", "zeta", 30, runId);
        WriteLane("other", "unrelated", 1, "different-run");

        var text = Print();

        Assert.Contains("live-attempt: kind=train members=alpha,beta attempt=train-one target=\"unit tests\" heartbeat_age=30s verdict=RUNNING", text);
        Assert.Contains("host: verdict=RUNNING live-attempts=1 running=1 stalled=0 slots=2", text);
        Assert.True(text.IndexOf("slot-1:", StringComparison.Ordinal) < text.IndexOf("live-attempt:", StringComparison.Ordinal));
    }

    [Fact]
    public void SilentIndexedGoalStallsAndSettledOrUnindexedAttemptsAreExcluded()
    {
        SaveGoal("active", ConductorParallelAcceptanceAttemptOutcome.Running);
        SaveGoal("finished", ConductorParallelAcceptanceAttemptOutcome.Passed);
        SaveGoal("unindexed", ConductorParallelAcceptanceAttemptOutcome.Running, indexed: false);
        SaveGroup("settled", "Passed");
        WriteLane("active", "compile", 660, "active");

        var text = Print();

        Assert.Contains("live-attempt: kind=goal members=alpha attempt=active target=compile heartbeat_age=11m verdict=STALLED", text);
        Assert.Contains("host: verdict=STALLED live-attempts=1 running=0 stalled=1 slots=2", text);
        Assert.DoesNotContain("finished", text);
        Assert.DoesNotContain("settled", text);
        Assert.DoesNotContain("unindexed", text);
    }

    [Fact]
    public void InvalidIndexedMetadataReportsPartialCensusAndKeepsValidRows()
    {
        SaveGoal("broken", ConductorParallelAcceptanceAttemptOutcome.Running);
        SaveGoal("wrong", ConductorParallelAcceptanceAttemptOutcome.Running);
        SaveGoal("missing", ConductorParallelAcceptanceAttemptOutcome.Running);
        SaveGoal("valid", ConductorParallelAcceptanceAttemptOutcome.Running);
        File.WriteAllText(Path.Combine(Attempts, "alpha", "broken.attempt.json"), "{");
        File.Copy(Path.Combine(Attempts, "alpha", "valid.attempt.json"),
            Path.Combine(Attempts, "alpha", "wrong.attempt.json"), overwrite: true);
        File.Delete(Path.Combine(Attempts, "alpha", "missing.attempt.json"));

        var text = Print(_ => false);

        Assert.Contains("live-attempt-census: source=index census=partial reason=unreadable goal=alpha attempt=broken", text);
        Assert.Contains("live-attempt-census: source=index census=partial reason=identity-mismatch goal=alpha attempt=wrong", text);
        Assert.DoesNotContain("attempt=missing", text);
        Assert.Contains("live-attempt: kind=goal members=alpha attempt=valid", text);
        Assert.Contains("host: verdict=RUNNING live-attempts=1 running=1 stalled=0", text);
    }

    [Fact]
    public void CoordinatorHeartbeatSuppliesProgressWhenLanesAreUnreadable()
    {
        SaveGoal("fallback", ConductorParallelAcceptanceAttemptOutcome.Running);
        File.WriteAllText(Path.Combine(Attempts, "alpha", "fallback.heartbeat.json"),
            JsonSerializer.Serialize(new { state = "running", lastProgressAt = Now.AddMinutes(-11) }));
        Assert.Contains("attempt=fallback target=unknown heartbeat_age=11m verdict=STALLED", Print(_ => false));
    }

    [Theory]
    [InlineData(true, "STALLED")]
    [InlineData(false, "RUNNING")]
    public void MissingHeartbeatRequiresPositiveOwnerAbsence(bool absent, string expected)
    {
        SaveGroup("pending");
        var text = Print(pid => pid == 123 && absent);
        Assert.Contains($"attempt=pending target=unknown heartbeat_age=unknown verdict={expected}", text);
        Assert.Contains($"host: verdict={expected} live-attempts=1", text);
    }

    [Fact]
    public void EmptyWorkspaceHasNoIdentityDisclaimer()
    {
        var text = Print();
        Assert.Contains("host: verdict=NONE running=0 stalled=0 slots=2", text);
        Assert.DoesNotContain("live-attempt:", text);
        Assert.DoesNotContain("verify the exact attempt and process identity", text);
    }

    private string Print(Func<int, bool>? absent = null)
    {
        GateHeartbeatStatus[] slots =
        [
            new(0, "slot0", false, "missing", null, null, null),
            new(1, "slot1", false, "missing", null, null, null)
        ];
        var snapshot = GateStatusLiveAttemptDetail.Read(_root, Now, absent);
        return CaptureConsole(() => GateStatusTextView.Print(slots, Now, liveAttempts: snapshot));
    }

    private void SaveGroup(string id, string outcome = "Running")
    {
        var path = Path.Combine(_root, "grouped-gate-attempts", id, id + ".attempt.json");
        ConductorGroupedGateAttemptCoordinator.Save(new ConductorGroupedGateAttempt(id, "train",
            [new("alpha", "a", "b", [], [], default), new("beta", "c", "d", [], [], default)],
            "main", "tree", "manifest", "identity", Now.AddHours(-1), 123, 1, path,
            "", "", "", "", _root, "{}", Outcome: outcome));
    }

    private void SaveGoal(string id, ConductorParallelAcceptanceAttemptOutcome outcome, bool indexed = true)
    {
        var index = new LiveAcceptanceAttemptIndex(Attempts);
        var entry = new LiveAcceptanceAttemptIndex.Entry("alpha", id);
        var path = index.GetMetadataPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var attempt = new ConductorParallelAcceptanceAttempt(id, "alpha", "alpha", 0, null, null,
            Now.AddHours(-1), Now, 123, outcome, "", "", "", Path.Combine(Attempts, "alpha", id + ".heartbeat.json"), "", path);
        void Publish() => File.WriteAllText(path, JsonSerializer.Serialize(attempt, JsonSerializerOptions.Web));
        if (indexed)
        {
            index.PublishBeforeFirstMetadata(entry, path, Publish);
            var snapshot = Assert.IsType<LiveAcceptanceAttemptIndex.Snapshot>(index.Read());
            index.TryRebuild(snapshot, snapshot.Entries);
        }
        else
            Publish();
    }

    private void WriteLane(string prefix, string target, int seconds, string runId)
    {
        var path = Path.Combine(Attempts, "alpha", prefix + ".lane.gate-heartbeat.json");
        GateHeartbeatArtifacts.Write(path, new GateHeartbeatSnapshot("alpha", "check", target, null, 123, null,
            "running", Now.AddHours(-1), Now, Now.AddSeconds(-seconds), 0, 0, 0, RunId: runId));
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
