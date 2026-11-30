using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reads the candidate documentation and drives private SQLite files with a manual clock.
public sealed class SoloBaselineRepairCheckLifecycleModelTests
{
    [Theory]
    [InlineData("passed", "CheckCompleted")]
    [InlineData("unresolved", "CheckUnresolved")]
    public void Every_documented_check_start_state_replays_and_reaches_its_terminal_exit(string receiptOutcome, string exit)
    {
        var states = ReadCheckStates();
        Assert.Equal(new[] { "Requested", "Claimed", "ExecutionStaged" }, states.Active);
        Assert.Equal(new[] { "CheckCompleted", "CheckUnresolved" }, states.Terminal);
        Assert.Contains(exit, states.Terminal);

        foreach (var start in states.Active)
            Drive(start, receiptOutcome, Enum.Parse<SoloRepairCheckState>(exit));
    }

    [Fact]
    public void M3_documents_the_enforced_writer_the_claim_bound_and_pending_slices()
    {
        var section = ReadM3();
        const string writer = "`SoloBaselineRepairTransitions.Apply`";
        var checkRows = section.Split('\n').Where(line => line.Contains(writer, StringComparison.Ordinal)).ToArray();
        Assert.Contains(checkRows, row => row.StartsWith("| Requested |", StringComparison.Ordinal) && row.Contains("| Claimed |"));
        Assert.Contains(checkRows, row => row.StartsWith("| Claimed |", StringComparison.Ordinal) && row.Contains("| ExecutionStaged |"));
        Assert.Contains(checkRows, row => row.StartsWith("| Claimed or ExecutionStaged |", StringComparison.Ordinal) &&
            row.Contains("| CheckCompleted or CheckUnresolved |") && row.Contains("60 minutes from claim"));
        Assert.Contains(checkRows, row => row.StartsWith("| Absent check |", StringComparison.Ordinal) &&
            row.Contains("effect acknowledged"));
        Assert.Contains("Requested has no persisted row or deadline", section);
        Assert.Contains("No background sweep expires idle requests", section);
        Assert.Contains("Revision wait, intake, binding, dependency and attribution disposition remain pending", section);
        var pendingRows = section.Split('\n').Where(line => line.Contains("| Pending follow-up |")).ToArray();
        foreach (var transition in new[] { "RevisionWaitEscalated", "IntakeEscalated", "RepairEscalated",
                     "obligation deadline", "AttributionEscalated" })
            Assert.Contains(pendingRows, row => row.Contains(transition, StringComparison.Ordinal));
    }

    private static void Drive(string start, string receiptOutcome, SoloRepairCheckState exit)
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "request";
        var claim = new SoloRepairCheckEvent.Claim(key);
        var deadline = new SoloRepairCheckEvent.Deadline(key);
        var staged = new SoloRepairCheckEvent.Stage(key, new(receiptOutcome, "verifier receipt", []));

        if (start == "Requested")
        {
            Assert.Null(check.ClaimTime(key));
            Assert.Equal(new(SoloRepairCheckTransitionKind.Rejected, SoloRepairCheckState.Requested,
                SoloRepairCheckRejection.NoClaim), check.Apply(deadline));
        }

        var claimedAt = check.Clock.GetUtcNow();
        Assert.Equal(SoloRepairCheckState.Claimed, check.Apply(claim).State);
        if (start == "ExecutionStaged")
            Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.ExecutionStaged), check.Apply(staged));

        check.Clock.Advance(TimeSpan.FromMinutes(59));
        if (start == "ExecutionStaged")
        {
            Assert.Equal(new(SoloRepairCheckTransitionKind.Replayed, SoloRepairCheckState.ExecutionStaged), check.Apply(staged));
            var conflicting = staged with { Receipt = staged.Receipt with { Detail = "conflicting" } };
            Assert.Equal(SoloRepairCheckRejection.ConflictingEvidence, check.Apply(conflicting).Rejection);
            Assert.Equal(staged.Receipt.Detail, check.Store.ReadCheckExecution(key)?.Detail);
        }
        else
        {
            Assert.Equal(new(SoloRepairCheckTransitionKind.Replayed, SoloRepairCheckState.Claimed), check.Apply(claim));
        }
        Assert.Equal(claimedAt.UtcTicks, check.ClaimTime(key));
        Assert.Equal(SoloRepairCheckRejection.NotDue, check.Apply(deadline).Rejection);
        Assert.Null(check.ResultJson(key));

        SoloRepairCheckTransitionOutcome result;
        if (start != "ExecutionStaged" && exit == SoloRepairCheckState.CheckCompleted)
        {
            result = check.Apply(new SoloRepairCheckEvent.Complete(key, staged.Receipt));
        }
        else
        {
            check.Clock.Advance(TimeSpan.FromMinutes(1));
            result = check.Apply(deadline);
        }

        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, exit), result);
        Assert.True(check.Clock.GetUtcNow() - claimedAt <= TimeSpan.FromMinutes(60));
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(check.Store.ReadCheck(key));
        Assert.Equal(receiptOutcome, receipt.Outcome);
        if (start == "ExecutionStaged") Assert.Equal(staged.Receipt.Detail, receipt.Detail);
        Assert.Null(check.Store.ReadCheckExecution(key));
        var serialized = Assert.IsType<string>(check.ResultJson(key));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Replayed, exit), check.Apply(deadline));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Replayed, exit), check.Apply(claim));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Rejected, exit, SoloRepairCheckRejection.AlreadyCompleted),
            check.Apply(new SoloRepairCheckEvent.Complete(key, receipt)));
        Assert.Equal(serialized, check.ResultJson(key));
    }

    private static (string[] Active, string[] Terminal) ReadCheckStates()
    {
        var match = Regex.Match(ReadM3(),
            @"A check is (\w+) before claim, (\w+) with a null result, or (\w+) until the result is committed\. (\w+) and (\w+) are terminal");
        Assert.True(match.Success, "M3 is missing its check state definitions.");
        return ([match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value],
            [match.Groups[4].Value, match.Groups[5].Value]);
    }

    private static string ReadM3()
    {
        var document = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var start = document.IndexOf("## M3.", StringComparison.Ordinal);
        var end = document.IndexOf("## M4.", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Expected the M3 section before M4.");
        return document[start..end];
    }
}
