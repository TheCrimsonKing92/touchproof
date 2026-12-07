using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its log directory, clock, and diagnostic output.
public sealed class ConductEventLogBlockedRotationTests : IDisposable
{
    private const long MaxBytes = 1;
    private const string Seed = "before rotation";
    private readonly string _directory = Directory.CreateTempSubdirectory("conduct-blocked-rotation-").FullName;
    private DateTimeOffset _now = new(2026, 11, 25, 21, 10, 0, TimeSpan.Zero);

    private string LogPath => Path.Combine(_directory, ConductEventLogWriter.CurrentFileName);

    [Fact]
    public void RequiredAppend_WhenRenameSharingDeniedOverLimit_AppendsToActiveFile()
    {
        RequireWindows();
        var writer = SeedOverLimit();
        using var reader = OpenRotationBlocker();

        Assert.True(writer.AppendRequired("fixture", null, "required append"));

        Assert.Equal([Seed, "required append"], ReadDetails(LogPath));
        Assert.Empty(FindRotatedLogs());
    }

    [Fact]
    public void DirectAppend_WhenRenameSharingDeniedOverLimit_AppendsToActiveFile()
    {
        RequireWindows();
        var writer = SeedOverLimit();
        using var reader = OpenRotationBlocker();

        writer.Append("fixture", null, "direct append");

        Assert.Equal([Seed, "direct append"], ReadDetails(LogPath));
        Assert.Empty(FindRotatedLogs());
    }

    [Fact]
    public void NextAppend_AfterBlockingReaderCloses_RotatesLog()
    {
        RequireWindows();
        var writer = SeedOverLimit();
        using (OpenRotationBlocker())
        {
            Assert.True(writer.AppendRequired("fixture", null, "during block"));
            Assert.Empty(FindRotatedLogs());
        }

        _now = _now.AddSeconds(1);
        Assert.True(writer.AppendRequired("fixture", null, "after release"));

        var rotatedPath = Assert.Single(FindRotatedLogs());
        Assert.Equal("conduct-events-20261125211001.log", Path.GetFileName(rotatedPath));
        Assert.Equal([Seed, "during block"], ReadDetails(rotatedPath));
        Assert.Equal(["after release"], ReadDetails(LogPath));
    }

    [Fact]
    public void GateProgressAppends_WhenWriterCannotRecord_DoNotThrowAndReportLossOnce()
    {
        const string failureMessage = "fixture could not stage a pending event";
        var attempts = 0;
        var writer = new ConductEventLogWriter(LogPath, beforeRequiredEventDrain: () =>
        {
            attempts++;
            throw new IOException(failureMessage);
        });
        using var output = new StringWriter();
        var singleReporter = new ConductEventRecordingLossReporter(output);
        var cohortReporter = new ConductEventRecordingLossReporter(output);
        var members = new[] { Member('1'), Member('2') };
        var identity = AcceptanceCohortIdentity.Create(members, new string('c', 40), new string('d', 40), "manifest-v1");
        var progress = Progress(members[0].GoalId);

        for (var i = 0; i < 2; i++)
        {
            GateProgressConductEvents.Append(writer, members[0].GoalId, progress, singleReporter);
            GateProgressConductEvents.AppendCohort(writer, identity, members, progress, lossReporter: cohortReporter);
        }

        Assert.Equal(6, attempts);
        Assert.False(File.Exists(LogPath));
        using var lines = new StringReader(output.ToString());
        Assert.Equal($"CONDUCT_EVENT_RECORDING_LOST path={LogPath} error={failureMessage}", lines.ReadLine());
        Assert.Null(lines.ReadLine());
    }

    [Fact]
    public void GateProgressAppend_WhenEventStaysPending_DoesNotReportLoss()
    {
        RequireWindows();
        var writer = SeedOverLimit();
        using var reader = OpenRotationBlocker(FileShare.Read);
        Assert.Throws<IOException>(() =>
        {
            using var blockedWriter = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        });
        using var output = new StringWriter();
        var goalId = new GoalId(new string('1', 32));
        var progress = Progress(goalId);

        GateProgressConductEvents.Append(writer, goalId, progress, new ConductEventRecordingLossReporter(output));

        var pendingDirectory = Path.Combine(_directory, ConductEventLogWriter.PendingEventsDirectoryName);
        var pendingPath = Assert.Single(Directory.GetFiles(pendingDirectory, "*.jsonl"));
        Assert.Equal([GateProgressConductEvents.Format(progress)], ReadDetails(pendingPath));
        Assert.Equal([Seed], ReadDetails(LogPath));
        Assert.Empty(FindRotatedLogs());
        Assert.Empty(output.ToString());
    }

    private ConductEventLogWriter SeedOverLimit()
    {
        var writer = new ConductEventLogWriter(LogPath, maxBytes: MaxBytes, utcNow: () => _now);
        writer.Append("fixture", null, Seed);
        Assert.True(new FileInfo(LogPath).Length > MaxBytes);
        return writer;
    }

    private FileStream OpenRotationBlocker(FileShare share = FileShare.ReadWrite)
    {
        var reader = new FileStream(LogPath, FileMode.Open, FileAccess.Read, share);
        try
        {
            Assert.Throws<IOException>(() => File.Move(LogPath, Path.Combine(_directory, "rename-probe.log")));
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private string[] FindRotatedLogs() => Directory.GetFiles(_directory, "conduct-events-*.log");

    private static string[] ReadDetails(string path) => File.ReadAllLines(path).Select(line =>
    {
        using var json = JsonDocument.Parse(line);
        return json.RootElement.GetProperty("detail").GetString()!;
    }).ToArray();

    private static AcceptanceCohortMemberBinding Member(char digit) => new(new GoalId(new string(digit, 32)),
        new string('a', 40), new string('b', 40), ["src/A.cs"], ["resource:a"], ChangeRiskTier.Behavior,
        ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected");

    private AcceptanceGateProgress Progress(GoalId goalId) => new(
        GoalId: goalId.Value, Phase: "verification-check", CurrentTarget: "fixture",
        SlotIndex: null, ProcessId: null, ChildProcessId: null,
        StartedAt: _now, LastObservedAt: _now, LastProgressAt: _now, Elapsed: TimeSpan.Zero,
        OutputBytes: 0, HeartbeatPath: "fixture-heartbeat.json");

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Requires Windows file sharing for rename denial.");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
