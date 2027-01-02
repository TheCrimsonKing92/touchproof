using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: each test owns a private merge-train database.
public sealed class PassedPairReservationStreakTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reservation-streak-").FullName;
    private string Database => Path.Combine(_root, "merge-train-acceptance.db");

    [Fact]
    public void Streak_IncrementedThroughOneStore_ReadsBackThroughSecondInstanceAndResets()
    {
        var goal = GoalId.New();
        var first = new MergeTrainAcceptanceStore(Database);
        Assert.Equal(0, first.ReadReservationStreak(goal).Count);
        var writer = Assert.IsType<PassedPairReservationStreakTable>(first.ReservationStreakWriter);
        writer.Increment(goal, "pair-changed");
        writer.Increment(goal, "minimum-members");
        writer.MarkReported(goal);

        var second = new MergeTrainAcceptanceStore(Database);
        Assert.Equal(new PassedPairReservationStreak(2, "minimum-members", true), second.ReadReservationStreak(goal));
        second.ReservationStreakWriter!.Reset(goal);
        Assert.Equal(new PassedPairReservationStreak(0, null, false), first.ReadReservationStreak(goal));
    }

    [Fact]
    public void Setup_CreatesStreakTableAtVersionThree()
    {
        MergeTrainAcceptanceStore.Setup(Database);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='merge_train_passed_pair_reservation_streaks'";
        Assert.Equal("merge_train_passed_pair_reservation_streaks", command.ExecuteScalar());
        Assert.Equal(3, StoreSchemaRegistry.MergeTrainAcceptance.CurrentVersion);
        Assert.Equal(3, StoreSchemaVersions.Read(connection, StoreSchemaRegistry.MergeTrainAcceptance.StoreName));
    }

    [Fact]
    public void ReadOnlyOpener_ExposesNoStreakWriter()
    {
        MergeTrainAcceptanceStore.Setup(Database);
        var reader = MergeTrainAcceptanceStore.OpenReadOnly(Database);
        Assert.Null(reader.ReservationStreakWriter);
        Assert.Equal(0, reader.ReadReservationStreak(GoalId.New()).Count);
    }

    [Fact]
    public void ReleaseDecision_ReadsStreakWithoutWriting()
    {
        var goal = GoalId.New();
        var store = new MergeTrainAcceptanceStore(Database);
        for (var i = 0; i < SoloRepairPassedPairReservation.PassedPairReservationExpiryBound; i++)
            store.ReservationStreakWriter!.Increment(goal, "minimum-members");
        var reader = MergeTrainAcceptanceStore.OpenReadOnly(Database);
        var before = File.ReadAllBytes(Database);
        var release = SoloRepairPassedPairReservation.DecideRelease(reader.ReadReservationStreak, goal);
        Assert.Equal(new PassedPairReservationStreak(3, "minimum-members", false), release);
        Assert.Equal(before, File.ReadAllBytes(Database));
        Assert.Equal(release, store.ReadReservationStreak(goal));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
