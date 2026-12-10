using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class LogRotationWriterTests : IDisposable
{
    private const int CliThreshold = 1_048_576;
    private static readonly DateTimeOffset Stamp = new(2026, 12, 10, 12, 30, 45, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rotation-writers-");
    private string ConductPath => Path.Combine(_root.FullName, ConductEventLogWriter.CurrentFileName);
    private string ChangePath => Path.Combine(_root.FullName, ChangeStreamWriter.FileName);
    private string TimingPath => Path.Combine(_root.FullName, "cli-timing.jsonl");
    private string SweepPath => Path.Combine(_root.FullName, CliStartupSweepOutcomeLog.FileName);
    private OrphanWorktreeSweepOutcome SweepOutcome => new(_root.FullName, null, "removed", 1, null, "cli-startup:test");

    [Fact]
    public void Conduct_generation_reader_finds_rotated_events()
    {
        var writer = new ConductEventLogWriter(ConductPath, maxBytes: 1, utcNow: () => Stamp);
        writer.Append("fixture", null, "before");
        writer.Append("fixture", null, "after");

        var archived = Assert.Single(ConductEventLogGenerations.ListRotated(ConductPath, writerNamesOnly: true));
        Assert.Equal("conduct-events-20261210123045.log", Path.GetFileName(archived));
        Assert.Contains("before", File.ReadAllText(archived), StringComparison.Ordinal);
        Assert.Contains("after", File.ReadAllText(ConductPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Change_stream_reader_finds_sequence_in_a_rotated_generation()
    {
        var writer = new ChangeStreamWriter(ChangePath, maxBytes: 1);
        writer.Append("goal", "g", "before", Stamp);
        writer.Append("goal", "g", "after", Stamp);

        Assert.True(File.Exists(Path.Combine(_root.FullName, "change-stream-20261210123045.log")));
        Assert.Equal(2, ChangeStreamWriter.PeekHighestSequence(ChangePath));
        File.Delete(ChangePath);
        Assert.Equal(1, ChangeStreamWriter.PeekHighestSequence(ChangePath));
    }

    [Fact]
    public void Timing_reader_finds_the_archived_sample()
    {
        CliTimingLogWriter.Append(_root.FullName, new
        {
            timestamp = Stamp, launcher_path = "built", launcher_elapsed_ms = 4, padding = new string('x', CliThreshold)
        });
        CliTimingLogWriter.Append(_root.FullName, new
        {
            timestamp = Stamp, launcher_path = "fast", launcher_elapsed_ms = 1
        });

        var archived = Assert.Single(_root.GetFiles("cli-timing-*.jsonl"));
        Assert.Matches(@"^cli-timing-\d{14}\.jsonl$", archived.Name);
        var report = OwnerDigestCliLatency.Read(_root.FullName, Stamp, Stamp.AddMinutes(1));
        Assert.Equal(1, report.BuiltCount);
        Assert.Equal(1, Assert.Single(report.Paths, entry => entry.Path == "fast").Count);
    }

    [Fact]
    public void Startup_sweep_rotates_to_dot_one_and_shifts_the_existing_archives()
    {
        var seed = new string('x', CliThreshold);
        File.WriteAllText(SweepPath, seed);
        File.WriteAllText(SweepPath + ".1", "previous");
        File.WriteAllText(SweepPath + ".8", "expired");

        CliStartupSweepOutcomeLog.Append(_root.FullName, SweepOutcome);

        Assert.Equal(seed, File.ReadAllText(SweepPath + ".1"));
        Assert.Equal("previous", File.ReadAllText(SweepPath + ".2"));
        Assert.False(File.Exists(SweepPath + ".8"));
        Assert.Contains("cli-startup:test", File.ReadAllText(SweepPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Conduct_archive_failure_still_appends_the_event()
    {
        RequireWindows();
        var writer = new ConductEventLogWriter(ConductPath, maxBytes: 1, utcNow: () => Stamp);
        writer.Append("fixture", null, "before");
        using var blocker = HoldWithoutDeleteShare(ConductPath);

        writer.Append("fixture", null, "after");

        Assert.Contains("after", File.ReadAllText(ConductPath), StringComparison.Ordinal);
        Assert.Empty(ConductEventLogGenerations.ListRotated(ConductPath, writerNamesOnly: true));
    }

    [Fact]
    public void Change_stream_archive_failure_surfaces_and_leaves_active_file_writable()
    {
        RequireWindows();
        var writer = new ChangeStreamWriter(ChangePath, maxBytes: 1);
        writer.Append("goal", "g", "before", Stamp);
        var original = File.ReadAllText(ChangePath);
        using var blocker = HoldWithoutDeleteShare(ChangePath);

        Assert.ThrowsAny<IOException>(() => { writer.Append("goal", "g", "after", Stamp); });
        AssertUnchangedAndWritable(ChangePath, original);
    }

    [Fact]
    public void Timing_archive_failure_surfaces_and_leaves_active_file_writable()
    {
        RequireWindows();
        var seed = new string('x', CliThreshold);
        File.WriteAllText(TimingPath, seed);
        using var blocker = HoldWithoutDeleteShare(TimingPath);

        Assert.ThrowsAny<IOException>(() => CliTimingLogWriter.Append(_root.FullName, new { timestamp = Stamp }));
        AssertUnchangedAndWritable(TimingPath, seed);
    }

    [Fact]
    public void Timing_writer_appends_when_an_expired_archive_is_locked()
    {
        RequireWindows();
        var seed = new string('x', CliThreshold);
        File.WriteAllText(TimingPath, seed);
        File.SetLastWriteTimeUtc(TimingPath, Stamp.UtcDateTime);
        var archives = Enumerable.Range(0, 9)
            .Select(index => Path.Combine(_root.FullName, $"cli-timing-2000010100000{index}.jsonl"))
            .ToArray();
        foreach (var archive in archives)
        {
            File.WriteAllText(archive, "old");
            File.SetLastWriteTimeUtc(archive, Stamp.AddMinutes(-1).UtcDateTime);
        }
        using var blocker = HoldWithoutDeleteShare(archives[1]);

        CliTimingLogWriter.Append(_root.FullName, new { timestamp = Stamp, marker = "appended" });

        Assert.Contains("appended", File.ReadAllText(TimingPath), StringComparison.Ordinal);
        Assert.True(File.Exists(archives[1]));
        Assert.False(File.Exists(archives[0]));
        var newArchive = Assert.Single(_root.GetFiles("cli-timing-*.jsonl"),
            archive => !archives.Contains(archive.FullName));
        Assert.Equal(seed, File.ReadAllText(newArchive.FullName));
    }

    [Fact]
    public void Startup_sweep_archive_failure_is_contained_and_leaves_active_file_writable()
    {
        RequireWindows();
        var seed = new string('x', CliThreshold);
        File.WriteAllText(SweepPath, seed);
        File.WriteAllText(SweepPath + ".8", "occupied");
        using var blocker = HoldWithoutDeleteShare(SweepPath + ".8");

        CliStartupSweepOutcomeLog.Append(_root.FullName, SweepOutcome);

        Assert.False(File.Exists(SweepPath + ".1"));
        AssertUnchangedAndWritable(SweepPath, seed);
    }

    private static void AssertUnchangedAndWritable(string path, string original)
    {
        Assert.Equal(original, File.ReadAllText(path));
        File.AppendAllText(path, " appended");
        Assert.Equal(original + " appended", File.ReadAllText(path));
    }

    private static FileStream HoldWithoutDeleteShare(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Requires Windows file sharing to block an archive operation.");
    }

    public void Dispose() => _root.Delete(recursive: true);
}
