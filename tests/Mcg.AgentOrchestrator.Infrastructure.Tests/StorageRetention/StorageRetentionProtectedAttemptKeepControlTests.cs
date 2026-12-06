using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class StorageRetentionProtectedAttemptKeepControlTests
{
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;

    [Xunit.Theory]
    [Xunit.InlineData("within-window", GoalStatus.Completed, 2, "final-attempt")]
    [Xunit.InlineData("non-terminal", GoalStatus.Active, 20, "non-terminal-evidence-unbounded-by-policy")]
    [Xunit.InlineData("unreconciled", GoalStatus.Completed, 20, "attempt-is-unreconciled")]
    [Xunit.InlineData("operator", GoalStatus.Completed, 20, "within-grace-period")]
    public void KeepsAttemptFilesWhenProtectedAgingDoesNotApply(
        string scenario, GoalStatus goalStatus, int terminalDays, string reason)
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = scenario == "operator" ? "operator" : RetentionReclaimFixture.CompletedId;
        const string attemptId = "final";
        var log = fixture.WriteFlatAttempt(goalId, attemptId, 1, 21);
        var directory = Path.GetDirectoryName(log)!;
        var prefix = Path.Combine(directory, attemptId);
        var metadata = prefix + ".attempt.json";
        if (scenario == "unreconciled")
        {
            var json = JsonNode.Parse(File.ReadAllText(metadata))!.AsObject();
            Assert.True(json.Remove("reconciledAt"));
            File.WriteAllText(metadata, json.ToJsonString());
            File.SetLastWriteTimeUtc(metadata, Now.AddDays(-21).UtcDateTime);
        }
        fixture.WriteAgedFile(prefix + ".result.json", 21);
        fixture.WriteAgedFile(prefix + ".lane-plan.json", 21);
        fixture.WriteAgedFile(prefix + ".exit.txt", 21);
        fixture.WriteAgedFile(prefix + ".main.gate-heartbeat.json", 21);
        fixture.WriteAgedFile(prefix + ".main.launch-lock-summary.txt", 21);

        var trx = prefix + ".main.trx";
        File.WriteAllText(trx, """
            <TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            <Results><UnitTestResult testName="Example.Passes" outcome="Passed" /></Results></TestRun>
            """);
        File.SetLastWriteTimeUtc(trx, Now.AddDays(-21).UtcDateTime);
        var receipt = trx + ".test-identities.json";
        File.WriteAllText(receipt, $$"""
            {"source":"{{Path.GetFileName(trx)}}","testIdentities":[{"name":"Example.Passes","outcome":"Passed"}]}
            """);
        File.SetLastWriteTimeUtc(receipt, Now.AddDays(-1).UtcDateTime);

        var decisionPath = scenario is "non-terminal" or "unreconciled" ? directory : log;
        if (scenario == "operator")
        {
            decisionPath = Path.Combine(directory, attemptId);
            Directory.CreateDirectory(decisionPath);
            foreach (var path in Directory.GetFiles(directory))
                File.Move(path, Path.Combine(decisionPath, Path.GetFileName(path)));
        }
        var before = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllText);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, fixture.Goal(RetentionReclaimFixture.CompletedId, goalStatus)
            with { TerminalAt = Now.AddDays(-terminalDays) });

        var after = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllText);
        Assert.Equal(before.OrderBy(file => file.Key), after.OrderBy(file => file.Key));
        Assert.Contains(result.Decisions, decision => decision.Path == decisionPath && decision.Reason == reason &&
            decision.Action == (scenario == "unreconciled"
                ? EvidenceRetentionAction.DeferredLive
                : EvidenceRetentionAction.Preserved));
        Assert.DoesNotContain(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Deleted);
    }
}
