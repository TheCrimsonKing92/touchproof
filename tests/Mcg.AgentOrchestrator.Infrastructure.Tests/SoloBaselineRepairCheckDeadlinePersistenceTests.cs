using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns a private SQLite file and manual clock.
public sealed class SoloBaselineRepairCheckDeadlinePersistenceTests
{
    [Fact]
    public void Reopen_and_claim_replay_preserve_the_original_key_and_deadline()
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "original-request";
        var claimedAt = check.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(SoloRepairCheckTransitionKind.Applied, check.Apply(new SoloRepairCheckEvent.Claim(key)).Kind);
        Assert.Equal(claimedAt, check.ClaimTime(key));

        check.Reopen();
        check.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(SoloRepairCheckTransitionKind.Replayed, check.Apply(new SoloRepairCheckEvent.Claim(key)).Kind);
        Assert.Equal(claimedAt, check.ClaimTime(key));
        check.Clock.Advance(TimeSpan.FromMinutes(31));

        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.CheckUnresolved),
            check.Apply(new SoloRepairCheckEvent.Deadline(key)));
        Assert.Equal("unresolved", check.Store.ReadCheck(key)?.Outcome);
        Assert.Equal(claimedAt, check.ClaimTime(key));
    }

    [Fact]
    public void Legacy_unfinished_claim_adopts_one_window_without_resetting_it_on_reopen()
    {
        using var check = new SoloRepairCheckTestDatabase(legacyKey: "old-request");
        const string key = "old-request";
        Assert.Equal(DBNull.Value, check.ClaimTime(key));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.Claimed),
            check.Apply(new SoloRepairCheckEvent.Deadline(key)));
        var adoptedAt = check.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(adoptedAt, check.ClaimTime(key));

        check.Reopen();
        check.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(SoloRepairCheckRejection.NotDue, check.Apply(new SoloRepairCheckEvent.Deadline(key)).Rejection);
        check.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SoloRepairCheckState.CheckUnresolved, check.Apply(new SoloRepairCheckEvent.Deadline(key)).State);
        Assert.Equal("unresolved", check.Store.ReadCheck(key)?.Outcome);
        Assert.Equal(adoptedAt, check.ClaimTime(key));
    }
}
