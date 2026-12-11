using Mcg.AgentOrchestrator.Core;

public sealed class LogRotationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("log-rotation-");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 10, 12, 30, 45, TimeSpan.Zero);

    [Fact]
    public void Timestamped_rotation_uses_collision_suffix_and_keeps_newest_archives()
    {
        var path = Path.Combine(_root.FullName, "events.log");
        var collision = Path.Combine(_root.FullName, "events-20261210123045.log");
        var newest = Path.Combine(_root.FullName, "events-20261210123045-1.log");
        File.WriteAllText(path, "first record");
        File.WriteAllText(collision, "earlier archive");
        File.SetLastWriteTimeUtc(collision, Stamp.AddMinutes(-1).UtcDateTime);
        File.SetLastWriteTimeUtc(path, Stamp.UtcDateTime);

        var result = LogRotation.RotateTimestamped(path, 1, () => Stamp, keep: 1);

        Assert.Equal(LogRotationState.Rotated, result.State);
        Assert.Equal(newest, result.ArchivePath);
        Assert.Equal("first record", File.ReadAllText(newest));
        Assert.False(File.Exists(collision));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Timestamped_retention_can_expire_the_pending_archive()
    {
        var path = Path.Combine(_root.FullName, "events.log");
        var retained = Path.Combine(_root.FullName, "events-20261210122945.log");
        File.WriteAllText(path, "older record");
        File.WriteAllText(retained, "newer record");
        File.SetLastWriteTimeUtc(path, Stamp.AddMinutes(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(retained, Stamp.AddMinutes(-1).UtcDateTime);

        var result = LogRotation.RotateTimestamped(path, 1, () => Stamp, keep: 1);

        Assert.Equal(LogRotationState.Rotated, result.State);
        Assert.Equal(retained, Assert.Single(_root.GetFiles()).FullName);
        Assert.Equal("newer record", File.ReadAllText(retained));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timestamped_prune_failure_returns_original_error_and_keeps_log_writable(bool newArchiveExpires)
    {
        var path = Path.Combine(_root.FullName, "events.log");
        var expired = Path.Combine(_root.FullName, "events-20261210122945.log");
        File.WriteAllText(path, "before");
        File.WriteAllText(expired, "expired record");
        File.SetLastWriteTimeUtc(path, Stamp.UtcDateTime);
        File.SetLastWriteTimeUtc(expired, Stamp.AddMinutes(-1).UtcDateTime);
        if (newArchiveExpires)
        {
            var retained = Path.Combine(_root.FullName, "events-20261210123145.log");
            File.WriteAllText(retained, "retained record");
            File.SetLastWriteTimeUtc(retained, Stamp.AddMinutes(1).UtcDateTime);
        }
        var failure = new IOException("injected timestamped archive deletion failure");

        var result = LogRotation.RotateTimestamped(path, 1, () => Stamp, keep: 1, delete: archive =>
        {
            Assert.Equal(expired, archive);
            throw failure;
        });

        Assert.Equal(LogRotationState.Failed, result.State);
        Assert.Same(failure, result.Failure);
        Assert.Equal("expired record", File.ReadAllText(expired));
        Assert.Equal("before", File.ReadAllText(path));
        File.AppendAllText(path, " after");
        Assert.Equal("before after", File.ReadAllText(path));
    }

    [Fact]
    public void Best_effort_pruning_reports_the_failure_and_removes_other_expired_archives()
    {
        var path = Path.Combine(_root.FullName, "events.log");
        var blocked = Path.Combine(_root.FullName, "events-20261210122945.log");
        var expired = Path.Combine(_root.FullName, "events-20261210122845.log");
        File.WriteAllText(path, "before");
        File.WriteAllText(blocked, "blocked");
        File.WriteAllText(expired, "expired");
        File.SetLastWriteTimeUtc(path, Stamp.UtcDateTime);
        File.SetLastWriteTimeUtc(blocked, Stamp.AddMinutes(-1).UtcDateTime);
        File.SetLastWriteTimeUtc(expired, Stamp.AddMinutes(-2).UtcDateTime);
        var failure = new IOException("injected timestamped archive deletion failure");

        var result = LogRotation.RotateTimestamped(path, 1, () => Stamp, keep: 1, delete: archive =>
        {
            if (archive == blocked)
                throw failure;
            File.Delete(archive);
        }, continueOnPruneDeleteFailure: true);

        Assert.Equal(LogRotationState.Failed, result.State);
        Assert.Same(failure, result.Failure);
        var archived = Assert.IsType<string>(result.ArchivePath);
        Assert.Equal("before", File.ReadAllText(archived));
        Assert.Equal("blocked", File.ReadAllText(blocked));
        Assert.False(File.Exists(expired));
        File.AppendAllText(path, "after");
        Assert.Equal("after", File.ReadAllText(path));
    }

    [Fact]
    public void Timing_move_failure_preserves_all_eight_retained_archives()
    {
        var path = Path.Combine(_root.FullName, "cli-timing.jsonl");
        const int maxBytes = 1_048_576;
        var activeRecord = new string('a', maxBytes);
        File.WriteAllText(path, activeRecord);
        File.SetLastWriteTimeUtc(path, Stamp.UtcDateTime);

        var retainedArchives = new List<string>();
        for (var index = 0; index < 8; index++)
        {
            var archive = Path.Combine(_root.FullName, $"cli-timing-2026121012290{index}.jsonl");
            File.WriteAllText(archive, "retained record");
            File.SetLastWriteTimeUtc(archive, Stamp.AddMinutes(-1).UtcDateTime);
            retainedArchives.Add(archive);
        }

        var failure = new IOException("injected timing archive move failure");
        var result = LogRotation.RotateTimestamped(path, maxBytes, () => Stamp, keep: 8,
            move: (_, _) => throw failure);

        Assert.Equal(LogRotationState.Failed, result.State);
        Assert.Same(failure, result.Failure);
        Assert.Equal(retainedArchives, Directory.GetFiles(_root.FullName, "cli-timing-*.jsonl")
            .OrderBy(archive => archive, StringComparer.Ordinal));
        foreach (var archive in retainedArchives)
            Assert.Equal("retained record", File.ReadAllText(archive));
        File.AppendAllText(path, " after");
        Assert.Equal(activeRecord + " after", File.ReadAllText(path));
    }

    [Fact]
    public void Below_threshold_skips_archive_preparation()
    {
        var path = Path.Combine(_root.FullName, "small.log");
        File.WriteAllText(path, "a");
        var prepared = false;

        var result = LogRotation.RotateTimestamped(path, 2, () => Stamp,
            beforeArchive: () => prepared = true);

        Assert.Equal(LogRotationState.NotNeeded, result.State);
        Assert.False(prepared);
        Assert.Equal("a", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("conduct-events.log")]
    [InlineData("change-stream.log")]
    [InlineData("cli-timing.jsonl")]
    [InlineData("orphan-sweep-outcomes.log")]
    public void Archive_io_failure_returns_original_error_and_keeps_the_active_log_writable(string name)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, "before");
        var failure = new IOException("injected archive failure");

        var result = name == "orphan-sweep-outcomes.log"
            ? LogRotation.RotateNumbered(path, 1, 8, delete: _ => throw failure)
            : LogRotation.RotateTimestamped(path, 1, () => Stamp, move: (_, _) => throw failure);

        Assert.Equal(LogRotationState.Failed, result.State);
        Assert.Same(failure, result.Failure);
        Assert.Equal("before", File.ReadAllText(path));
        File.AppendAllText(path, " after");
        Assert.Equal("before after", File.ReadAllText(path));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
