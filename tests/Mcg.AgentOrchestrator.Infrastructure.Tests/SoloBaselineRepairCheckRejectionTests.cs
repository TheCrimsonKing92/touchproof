using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private SQLite files and a manual clock.
public sealed class SoloBaselineRepairCheckRejectionTests
{
    [Fact]
    public void Completion_after_timeout_and_effect_acknowledgment_cannot_change_the_recorded_receipt()
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "timed-request";
        check.Apply(new SoloRepairCheckEvent.Claim(key));
        check.Clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.CheckUnresolved),
            check.Apply(new SoloRepairCheckEvent.Deadline(key)));
        var expired = Assert.IsType<SoloRepairCheckReceipt>(check.Store.ReadCheck(key));
        var recorded = Assert.IsType<string>(check.ResultJson(key));
        Assert.Equal("unresolved", expired.Outcome);
        Assert.Empty(expired.Artifacts);
        Assert.Null(expired.Proof);

        var pass = new SoloRepairCheckReceipt("passed", "late", []);
        Assert.Equal(new(SoloRepairCheckTransitionKind.Rejected, SoloRepairCheckState.CheckUnresolved,
                SoloRepairCheckRejection.AlreadyCompleted),
            check.Apply(new SoloRepairCheckEvent.Complete(key, pass)));
        Assert.Equal(SoloRepairCheckRejection.ConflictingEvidence,
            check.Apply(new SoloRepairCheckEvent.AcknowledgeEffect(key, "late")).Rejection);
        Assert.Equal(recorded, check.ResultJson(key));
        Assert.Null(check.Store.ReadCheckExecution(key));
    }

    [Fact]
    public void Missing_claim_and_foreign_receipt_are_rejected_without_changing_either_key()
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "claimed";
        const string other = "other";
        var receipt = new SoloRepairCheckReceipt("passed", "wrong target", [],
            Proof: new(Path.Combine(check.Store.ResultDirectory(other), "focused-result.json"), "digest"));
        check.Apply(new SoloRepairCheckEvent.Claim(key));
        var claimTime = check.ClaimTime(key);
        check.Clock.Advance(TimeSpan.FromMinutes(60));

        foreach (var noClaim in new SoloRepairCheckEvent[]
        {
            new SoloRepairCheckEvent.Complete(other, receipt), new SoloRepairCheckEvent.Stage(other, receipt),
            new SoloRepairCheckEvent.Deadline(other)
        })
        {
            Assert.Equal(new(SoloRepairCheckTransitionKind.Rejected, SoloRepairCheckState.Requested,
                    SoloRepairCheckRejection.NoClaim), check.Apply(noClaim));
        }

        foreach (var mismatch in new SoloRepairCheckEvent.Evidence[]
        {
            new SoloRepairCheckEvent.Complete(key, receipt), new SoloRepairCheckEvent.Stage(key, receipt)
        })
        {
            Assert.Equal(new(SoloRepairCheckTransitionKind.Rejected, SoloRepairCheckState.Claimed,
                    SoloRepairCheckRejection.RequestMismatch), check.Apply(mismatch));
        }

        Assert.Null(check.ClaimTime(other));
        Assert.Null(check.Store.ReadCheckExecution(other));
        Assert.Equal(claimTime, check.ClaimTime(key));
        Assert.Null(check.ResultJson(key));
        Assert.Null(check.Store.ReadCheckExecution(key));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Overdue_evidence_reconciles_only_the_receipt_already_staged(
        bool stageEvent, bool previouslyStaged, bool identical)
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "timed-request";
        var prior = new SoloRepairCheckReceipt("passed", "prior", []);
        var late = identical ? prior : new SoloRepairCheckReceipt("passed", "late", []);
        check.Apply(new SoloRepairCheckEvent.Claim(key));
        if (previouslyStaged)
            Assert.Equal(SoloRepairCheckState.ExecutionStaged, check.Apply(new SoloRepairCheckEvent.Stage(key, prior)).State);
        check.Clock.Advance(TimeSpan.FromMinutes(60));

        var outcome = check.Apply(stageEvent
            ? new SoloRepairCheckEvent.Stage(key, late)
            : new SoloRepairCheckEvent.Complete(key, late));

        Assert.Equal(previouslyStaged ? SoloRepairCheckState.CheckCompleted : SoloRepairCheckState.CheckUnresolved, outcome.State);
        Assert.Equal(identical ? SoloRepairCheckTransitionKind.Replayed : SoloRepairCheckTransitionKind.Rejected, outcome.Kind);
        Assert.Equal(identical ? SoloRepairCheckRejection.None : SoloRepairCheckRejection.ExpiredLateExecution, outcome.Rejection);
        var recorded = Assert.IsType<SoloRepairCheckReceipt>(check.Store.ReadCheck(key));
        Assert.Equal(previouslyStaged ? "passed" : "unresolved", recorded.Outcome);
        if (previouslyStaged) Assert.Equal(prior.Detail, recorded.Detail);
        Assert.Null(check.Store.ReadCheckExecution(key));
    }

    [Fact]
    public void Effect_replay_preserves_the_first_delivery_and_has_no_claim_time()
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string effect = "effect";
        var acknowledgment = new SoloRepairCheckEvent.AcknowledgeEffect(effect, "first");
        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.CheckCompleted), check.Apply(acknowledgment));
        var recorded = Assert.IsType<string>(check.ResultJson(effect));
        check.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Replayed, SoloRepairCheckState.CheckCompleted),
            check.Apply(acknowledgment with { Detail = "second" }));
        Assert.Equal(recorded, check.ResultJson(effect));
        Assert.Equal(DBNull.Value, check.ClaimTime(effect));
    }
}
