using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class StorageRetentionProtectedAttemptReclaimTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;

    [Xunit.Theory]
    [Xunit.InlineData("acceptance-gate-attempts", 1)]
    [Xunit.InlineData("acceptance-gate-attempts", 21)]
    [Xunit.InlineData("pre-review-evidence-attempts", 1)]
    [Xunit.InlineData("pre-review-evidence-attempts", 21)]
    public void ReclaimsAgedLogsFromFinalAndLastFailingAttemptsAndKeepsConsumerFiles(string family, int trxAgeDays)
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(family), GoalId);
        Directory.CreateDirectory(directory);
        var attempts = new[] { WriteAttempt("failed", 1, "failed"), WriteAttempt("final", 2, "passed") };

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null,
            fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = Now.AddDays(-20) });

        foreach (var attempt in attempts)
        {
            Assert.False(File.Exists(attempt.Log));
            Assert.Contains(result.Decisions, decision => decision.Path == attempt.Log &&
                decision.Action == EvidenceRetentionAction.Deleted &&
                decision.Reason == "protected-attempt-verbose-past-terminal-window" &&
                decision.BytesReclaimed == attempt.LogLength &&
                decision.Eligibility == EvidenceEligibility.DeleteWhenSafe &&
                !string.IsNullOrEmpty(decision.FactRevision));
            Assert.All(attempt.Kept, file => Assert.Equal(file.Value, File.ReadAllText(file.Key)));
            Assert.False(File.Exists(attempt.Trx));
            using var receipt = JsonDocument.Parse(File.ReadAllText(attempt.Trx + ".test-identities.json"));
            Assert.Equal(GoalId, receipt.RootElement.GetProperty("goalId").GetString());
            Assert.Equal(attempt.Id, receipt.RootElement.GetProperty("attemptId").GetString());
            var identity = Assert.Single(receipt.RootElement.GetProperty("testIdentities").EnumerateArray());
            Assert.Equal("Example.Passes", identity.GetProperty("name").GetString());
        }

        (string Id, string Log, long LogLength, string Trx, Dictionary<string, string> Kept)
            WriteAttempt(string id, int ordinal, string outcome)
        {
            var prefix = Path.Combine(directory, id);
            var metadata = prefix + ".attempt.json";
            var log = fixture.WriteAgedFile(prefix + ".out.log", 21);
            var trx = prefix + ".main.trx";
            File.WriteAllText(trx, """
                <TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
                <Results><UnitTestResult testName="Example.Passes" outcome="Passed" /></Results></TestRun>
                """);
            File.SetLastWriteTimeUtc(trx, Now.AddDays(-trxAgeDays).UtcDateTime);
            File.WriteAllText(metadata, JsonSerializer.Serialize(new
            {
                attemptId = id,
                goalId = GoalId,
                ordinal,
                startedAt = Now.AddDays(-21),
                outcome,
                reconciledAt = Now.AddDays(-20)
            }));
            File.SetLastWriteTimeUtc(metadata, Now.AddDays(-21).UtcDateTime);
            var kept = new[]
            {
                metadata,
                fixture.WriteAgedFile(prefix + ".result.json", 21),
                fixture.WriteAgedFile(prefix + ".lane-plan.json", 21),
                fixture.WriteAgedFile(prefix + ".exit.txt", 21),
                fixture.WriteAgedFile(prefix + ".main.gate-heartbeat.json", 21),
                fixture.WriteAgedFile(prefix + ".main.launch-lock-summary.txt", 21)
            }.ToDictionary(path => path, File.ReadAllText);
            return (id, log, new FileInfo(log).Length, trx, kept);
        }
    }
}
