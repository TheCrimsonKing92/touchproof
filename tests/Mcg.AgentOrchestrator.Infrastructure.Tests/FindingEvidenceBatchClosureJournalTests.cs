using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its goal and journal directory.
public sealed class FindingEvidenceBatchClosureJournalTests : IDisposable
{
    private readonly string _root = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void SuccessfulClosureJournalsTheStagedEventAfterApply()
    {
        var (goal, closure) = CreateBatch();
        var journal = new GoalLifecycleEventWriter(_root);
        var written = new List<ProgressEvent>();

        Assert.True(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => true, () =>
        {
            Assert.Empty(written);
            return true;
        }, progress =>
        {
            written.Add(progress);
            journal.AppendTimelineEvent(progress);
        }));

        var staged = Assert.Single(goal.Timeline);
        Assert.Equal(ProgressKind.FindingEvidenceRequestRecorded, staged.Kind);
        Assert.Same(staged, Assert.Single(written));

        var line = Assert.Single(File.ReadLines(journal.EventFilePath(goal.Id)));
        var logged = Assert.IsType<StateLogLine>(StateLogDivergenceComparer.ParseLine(line));
        var stored = StateLogEntry.FromProgressEvent(staged);
        var withoutJournal = StateLogDivergenceComparer.Compare([stored], []);
        Assert.Equal(StateLogDivergenceClass.StoredOnly, Assert.Single(withoutJournal.Items).Class);

        var report = StateLogDivergenceComparer.Compare([stored], [logged]);
        Assert.DoesNotContain(report.Items, item =>
            item.Entry.Kind == nameof(ProgressKind.FindingEvidenceRequestRecorded) &&
            item.Class is StateLogDivergenceClass.StoredOnly or StateLogDivergenceClass.Lost);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectedClosureLeavesNoMarkerOrJournalWrite(bool isCurrent)
    {
        var (goal, closure) = CreateBatch();
        var written = new List<ProgressEvent>();
        var applyCalled = false;

        Assert.False(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => isCurrent, () =>
        {
            applyCalled = true;
            return false;
        }, written.Add));

        Assert.Equal(isCurrent, applyCalled);
        Assert.Empty(written);
        Assert.Empty(goal.Timeline);
    }

    [Fact]
    public void AlreadyClosedBatchKeepsItsOriginalTimelineAndJournalMarkers()
    {
        var (goal, closure) = CreateBatch();
        var journal = new GoalLifecycleEventWriter(_root);
        var path = journal.EventFilePath(goal.Id);

        Assert.True(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => true, () => true,
            journal.AppendTimelineEvent));
        var staged = Assert.Single(goal.Timeline);
        var line = Assert.Single(File.ReadLines(path));
        var written = new List<ProgressEvent>();

        Assert.False(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => true,
            () => throw new InvalidOperationException("The batch is already closed."), written.Add));

        Assert.Empty(written);
        Assert.Same(staged, Assert.Single(goal.Timeline));
        Assert.Equal(line, Assert.Single(File.ReadLines(path)));
    }

    [Fact]
    public void WriterFailurePropagatesAndKeepsTheAppliedMarker()
    {
        var (goal, closure) = CreateBatch();
        var failure = new IOException("Journal write failed.");
        var applied = false;

        var thrown = Assert.Throws<IOException>(() => FindingEvidenceBatchClosureAdmission.TryApply(
            goal, closure, () => true, () => applied = true, _ => throw failure));

        Assert.Same(failure, thrown);
        Assert.True(applied);
        Assert.Equal(ProgressKind.FindingEvidenceRequestRecorded, Assert.Single(goal.Timeline).Kind);
    }

    private static (Goal Goal, FindingEvidenceBatchClosure Closure) CreateBatch()
    {
        var task = new TaskSpec(TaskId.New(), "Request finding evidence", AgentRole.Reviewer);
        var goal = new Goal(GoalId.New(), "Journal finding-evidence closure", [task]);
        return (goal, new(new(task.Id, "abc1234", "round", "basis"), "settled"));
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
