using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalLifecycleEventWriterSharedCursorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly GoalId _goal = new AgentOrchestratorKernel().CreateGoal("Shared writer history").Id;

    private string EventPath => Path.Combine(_root, GoalEventFilePaths.RelativeGoalFile(_goal.Value));

    private GoalLifecycleEventWriter Writer() =>
        new(GoalEventFilePaths.EventsDirectory(_root), committed: _ =>
        {
            // The journal alone already sequences cursors. Check the writer lock at commit too.
            Assert.True(Monitor.IsEntered(GoalEventCursorRegistry.LockFor(EventPath)));
        });

    [Fact]
    public void AlternatingWritersStampConsecutiveCursors()
    {
        var first = Writer();
        var second = Writer();
        for (var i = 0; i < 10; i++)
        {
            first.AppendGoalCreated(_goal, "created");
            second.AppendClarificationNeeded(_goal, "question");
        }

        Assert.Equal(Enumerable.Range(0, 20), Cursors());
    }

    [Fact]
    public async Task ConcurrentWritersStampNoDuplicateCursor()
    {
        var writers = new[] { Writer(), Writer() };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(async index =>
        {
            var writer = writers[index % writers.Length];
            await start.Task.ConfigureAwait(false);
            for (var i = 0; i < 25; i++)
                writer.AppendClarificationNeeded(_goal, $"{index}-{i}");
        }).ToArray();

        start.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(Enumerable.Range(0, 200), Cursors());
    }

    [Fact]
    public void AppendSucceedsWhileReaderHoldsSharedHandle()
    {
        var second = Writer();
        Writer().AppendGoalCreated(_goal, "created");
        using var stream = File.Open(EventPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        second.AppendClarificationNeeded(_goal, "question");

        using var reader = new StreamReader(stream);
        Assert.NotNull(reader.ReadLine());
        var appended = JsonNode.Parse(reader.ReadLine()!)!;
        Assert.Equal("ClarificationNeeded", appended["eventType"]!.GetValue<string>());
        Assert.Equal(1, appended["cursor"]!.GetValue<int>());
        Assert.Null(reader.ReadLine());
    }

    [Fact]
    public void JournalAppendRetriesTransientExclusiveHandle()
    {
        Writer().AppendGoalCreated(_goal, "created");
        var original = File.ReadAllLines(EventPath).Single();
        var entry = new JsonObject
        {
            ["eventType"] = "ClarificationNeeded",
            ["goalId"] = _goal.Value,
            ["deliveryId"] = "transient-delivery"
        };
        using var holder = File.Open(EventPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var appendThread = Thread.CurrentThread;
        var sawViolation = false;

        // Release at the failed open, before the journal can retry or propagate the exception.
        void ReleaseOnViolation(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Thread.CurrentThread == appendThread && args.Exception is IOException error &&
                (error.HResult & 0xFFFF) is 32 or 33)
            {
                sawViolation = true;
                holder.Dispose();
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += ReleaseOnViolation;
        try
        {
            Assert.True(GoalEventsJournal.Append(EventPath, entry));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ReleaseOnViolation;
        }

        Assert.True(sawViolation);
        Assert.False(GoalEventsJournal.Append(EventPath, entry));
        Assert.Equal(new[] { 0, 1 }, Cursors());
        Assert.Equal(new[] { original, entry.ToJsonString() }, File.ReadAllLines(EventPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TruncationReseedsCursorToLineCount(int retained)
    {
        var writer = Writer();
        writer.AppendGoalCreated(_goal, "created");
        writer.AppendClarificationNeeded(_goal, "first");
        writer.AppendClarificationNeeded(_goal, "second");
        var prefix = File.ReadAllLines(EventPath).Take(retained).ToArray();
        File.WriteAllLines(EventPath, prefix);

        writer.AppendClarificationNeeded(_goal, "after truncation");
        Assert.Equal(Enumerable.Range(0, retained + 1), Cursors());
    }

    [Fact]
    public void DeliveryCheckAndAppendShareTheNormalizedFileLock()
    {
        var first = Writer();
        var second = Writer();
        first.AppendIdempotent(_goal, "delivery", writer =>
        {
            Assert.True(Monitor.IsEntered(GoalEventCursorRegistry.LockFor(second.EventFilePath(_goal))));
            writer.AppendGoalCreated(_goal, "created");
        });
        second.AppendIdempotent(_goal, "delivery", writer => writer.AppendGoalCreated(_goal, "duplicate"));
        Assert.Equal(new[] { 0 }, Cursors());
    }

    private int[] Cursors() =>
        File.ReadLines(EventPath).Select(line => JsonNode.Parse(line)!["cursor"]!.GetValue<int>()).ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
