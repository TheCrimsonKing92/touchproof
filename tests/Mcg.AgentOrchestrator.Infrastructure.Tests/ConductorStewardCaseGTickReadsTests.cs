using System.IO.Compression;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: injected clock and private journal, kernel and SQLite stores.
public sealed class ConductorStewardCaseGTickReadsTests
{
    private static readonly DateTime JournalWriteTime = new(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Grouped_attempts_are_read_once_per_eligible_tick(bool failRead)
    {
        var groupedReads = 0;
        var journalReads = 0;
        using var board = new Board(() =>
        {
            groupedReads++;
            return failRead ? throw new IOException("Unreadable grouped attempt") : [];
        }, (_, _) =>
        {
            journalReads++;
            return false;
        });
        var goals = Enumerable.Range(0, 5).Select(index => board.AddGoal($"Open trigger {index}")).ToArray();
        var unrelated = board.AddGoal("No open trigger");
        board.MakeGoalsQuiet();
        foreach (var goal in goals)
            board.OpenTrigger(goal);
        board.Kernel.RecordGoalPolicyDecision(unrelated.Id, "Recent activity");
        Assert.Equal(goals.Length, board.Triggers.OpenCaseGGoalIds().Count);

        board.Host.ServiceTick(board.Kernel, onlyGoalId: unrelated.Id.Value);
        Assert.Equal(0, groupedReads);
        Assert.Equal(0, journalReads);

        for (var tick = 1; tick <= 3; tick++)
        {
            board.Host.ServiceTick(board.Kernel);
            Assert.Equal(tick, groupedReads);
            Assert.Equal(goals.Length, board.Triggers.OpenCaseGGoalIds().Count);
        }

        Assert.Equal(failRead ? 0 : goals.Length, journalReads);
        Assert.False(File.Exists(board.ConductPath));
    }

    [Xunit.Fact]
    public void Journal_reads_follow_length_timestamp_and_existence_changes()
    {
        var observed = new List<bool>();
        using var board = new Board(() => [], (directory, id) =>
        {
            var result = ReadLandingEvidence(directory, id);
            observed.Add(result);
            return result;
        });
        var goal = board.AddGoal("Open Case G with a journal");
        board.MakeGoalsQuiet();
        board.OpenTrigger(goal);
        var journal = GoalOperationJournal.PathFor(board.Root, goal.Id);
        GoalOperationJournal.Completed(board.Root, goal, "conductor:cleanup");
        File.SetLastWriteTimeUtc(journal, JournalWriteTime);
        var originalLength = new FileInfo(journal).Length;

        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false }, observed);
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false }, observed);

        GoalOperationJournal.Completed(board.Root, goal, "conductor:land");
        File.SetLastWriteTimeUtc(journal, JournalWriteTime);
        var updatedLength = new FileInfo(journal).Length;
        Assert.NotEqual(originalLength, updatedLength);
        Assert.Equal(JournalWriteTime, File.GetLastWriteTimeUtc(journal));
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false, true }, observed);
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false, true }, observed);

        var later = JournalWriteTime.AddMinutes(1);
        File.SetLastWriteTimeUtc(journal, later);
        Assert.Equal(later, File.GetLastWriteTimeUtc(journal));
        Assert.Equal(updatedLength, new FileInfo(journal).Length);
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false, true, true }, observed);

        var landed = File.ReadAllBytes(journal);
        File.Delete(journal);
        board.Host.ServiceTick(board.Kernel);
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false, true, true, false }, observed);

        File.WriteAllBytes(journal, landed);
        File.SetLastWriteTimeUtc(journal, later);
        board.Host.ServiceTick(board.Kernel);
        Assert.Equal(new[] { false, true, true, false, true }, observed);
    }

    [Xunit.Fact]
    public void Case_G_fires_and_closes_the_expected_triggers()
    {
        Goal? solo = null;
        ConductorGroupedGateAttempt[] attempts = [];
        var landedJournalReads = 0;
        Goal? landed = null;
        using var board = new Board(() => attempts, (directory, id) =>
        {
            if (id == landed?.Id)
                landedJournalReads++;
            return ReadLandingEvidence(directory, id);
        }, id => id == solo?.Id);
        var stranded = board.AddGoal("Stranded");
        solo = board.AddGoal("Live acceptance attempt");
        var grouped = board.AddGoal("Live grouped gate");
        landed = board.AddGoal("Landing evidence");
        var queued = board.AddGoal("Queued behind occupants");
        board.MakeGoalsQuiet();
        board.OpenTrigger(solo);
        board.OpenTrigger(grouped);
        board.OpenTrigger(queued);
        attempts = [GroupedAttempt(grouped, null), GroupedAttempt(stranded, board.Clock.UtcNow)];
        GoalOperationJournal.Completed(board.Root, landed, "conductor:land");
        board.Host.UseAcceptanceOccupants(() => (new(["another acceptance occupant"]), 2),
            goal => goal.Id == queued.Id ? 1 : 2);

        board.Host.ServiceTick(board.Kernel);

        var stored = board.ReadCaseGRows();
        Assert.Equal(4, stored.Count);
        Assert.Equal((stranded.Tasks[^1].Id.Value, "serviced", "route-submitted"), stored[stranded.Id.Value]);
        foreach (var closed in new[] { solo, grouped, queued })
            Assert.Equal((closed.Tasks[^1].Id.Value, "serviced", "no-action"), stored[closed.Id.Value]);
        Assert.DoesNotContain(landed.Id.Value, stored.Keys);
        Assert.Empty(board.Triggers.OpenCaseGGoalIds());
        var log = File.ReadAllLines(board.ConductPath);
        Assert.Equal(4, log.Length);
        Assert.Contains(log, line => line.Contains("kind=reopen-regate case=G reason=reopen-regate-submitted"));
        Assert.Equal(2, log.Count(line => line.Contains("kind=no-action case=G reason=live-gate-started")));
        Assert.Single(log, line => line.Contains("kind=no-action case=G reason=queued-behind-occupants"));
        Assert.Equal(1, landedJournalReads);

        board.Host.ServiceTick(board.Kernel);

        Assert.Equal(1, landedJournalReads);
        Assert.Equal(log, File.ReadAllLines(board.ConductPath));
    }

    [Xunit.Fact]
    public void Journal_fingerprint_tracks_merged_compressed_archive_and_redirected_inputs()
    {
        using var board = new Board(() => []);
        var goal = board.AddGoal("Journal inputs");
        var directory = board.Root;
        var reads = new ConductorStewardCaseGTickReads(() => [], _ => directory);
        GoalOperationJournal.Completed(directory, goal, "conductor:cleanup");
        var plain = GoalOperationJournal.PathFor(directory, goal.Id);
        var compressed = plain + ".gz";
        var archive = GoalOperationJournal.ArchivePathFor(directory, goal.Id);
        Assert.False(reads.HasLandingEvidence(goal));

        var secondDirectory = Path.Combine(board.Root, "redirected");
        GoalOperationJournal.Completed(secondDirectory, goal, "conductor:land");
        var landingJournal = GoalOperationJournal.PathFor(secondDirectory, goal.Id);
        using (var destination = File.Create(compressed))
        using (var gzip = new GZipStream(destination, CompressionMode.Compress))
        using (var source = File.OpenRead(landingJournal))
            source.CopyTo(gzip);
        Assert.True(reads.HasLandingEvidence(goal));

        File.Delete(compressed);
        File.Delete(plain);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        File.Copy(landingJournal, archive);
        Assert.True(reads.HasLandingEvidence(goal));
        File.WriteAllText(archive, string.Empty);
        Assert.False(reads.HasLandingEvidence(goal));

        File.WriteAllText(plain, File.ReadAllText(landingJournal)
            .Replace("conductor:land", "conductor:noop", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(plain, JournalWriteTime);
        File.SetLastWriteTimeUtc(landingJournal, JournalWriteTime);
        Assert.Equal(new FileInfo(plain).Length, new FileInfo(landingJournal).Length);
        Assert.Equal(File.GetLastWriteTimeUtc(plain), File.GetLastWriteTimeUtc(landingJournal));
        Assert.False(reads.HasLandingEvidence(goal));
        directory = secondDirectory;
        Assert.True(reads.HasLandingEvidence(goal));
    }

    [Xunit.Fact]
    public void Failed_and_changed_journal_reads_are_retried()
    {
        using var board = new Board(() => []);
        var goal = board.AddGoal("Journal read race");
        var calls = 0;
        var reads = new ConductorStewardCaseGTickReads(() => [], _ => board.Root, (directory, id) =>
        {
            calls++;
            if (calls == 1)
                throw new IOException("Read failed");
            var result = ReadLandingEvidence(directory, id);
            if (calls == 2)
                GoalOperationJournal.Completed(directory, goal, "conductor:land");
            return result;
        });

        Assert.Throws<IOException>(() => reads.HasLandingEvidence(goal));
        Assert.False(reads.HasLandingEvidence(goal));
        Assert.True(reads.HasLandingEvidence(goal));
        Assert.True(reads.HasLandingEvidence(goal));
        Assert.Equal(3, calls);
    }

    private static bool ReadLandingEvidence(string directory, GoalId id) =>
        GoalOperationJournal.HasCompletedLandingEvidence(GoalOperationJournal.Read(directory, id));

    private static ConductorGroupedGateAttempt GroupedAttempt(Goal goal, DateTimeOffset? reconciledAt) =>
        new(goal.Id.Value, "cohort",
            [new(goal.Id.Value, StewardCaseGHarness.Sha, StewardCaseGHarness.Sha, [], [], default)],
            "main", "tree", "manifest", "identity", DateTimeOffset.UnixEpoch, 0, 0,
            "metadata", "result", "exit", "stdout", "stderr", ".", "{}", ReconciledAt: reconciledAt);

    private sealed class Board : IDisposable
    {
        private static ConductorStewardCaseG OpenTriggerDetector { get; } =
            new(_ => false, _ => false, _ => false, _ => StewardCaseGHarness.Sha);

        internal Board(Func<IEnumerable<ConductorGroupedGateAttempt>> readGroupedAttempts,
            Func<string, GoalId, bool>? readLandingEvidence = null, Func<GoalId, bool>? hasLiveAttempt = null)
        {
            Directory.CreateDirectory(Root);
            Kernel = new AgentOrchestratorKernel(Clock);
            Triggers = new ConductorStewardTriggerStore(TriggerPath);
            var reads = new ConductorStewardCaseGTickReads(readGroupedAttempts, _ => Root, readLandingEvidence);
            var caseG = new ConductorStewardCaseG(hasLiveAttempt ?? (_ => false), reads.InUnreconciledGroupedGate,
                reads.HasLandingEvidence, _ => StewardCaseGHarness.Sha, beginTick: reads.BeginTick);
            Host = new ConductorStewardHost(Triggers, new ConductorStewardTriggerDetector(), new StewardFakeModel(),
                new SqliteOperatorIntentStore(Path.Combine(Root, "intents.db"), Path.Combine(Root, "logs")),
                new AdjudicationEvidenceResolver(Root), _ => 7, _ => Root,
                new GoalLifecycleEventWriter(Path.Combine(Root, "lifecycle")),
                new ConductEventLogWriter(ConductPath, utcNow: () => Clock.UtcNow),
                utcNow: () => Clock.UtcNow, caseG: caseG);
        }

        internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"mcg-steward-g-reads-{Guid.NewGuid():N}");
        internal string ConductPath => Path.Combine(Root, "conduct-events.log");
        private string TriggerPath => Path.Combine(Root, "triggers.db");
        internal StewardCaseGHarness.StewardCaseGClock Clock { get; } = new();
        internal AgentOrchestratorKernel Kernel { get; }
        internal ConductorStewardHost Host { get; }
        internal ConductorStewardTriggerStore Triggers { get; }

        internal Goal AddGoal(string objective)
        {
            var task = new TaskSpec(TaskId.New(), "Implementation", AgentRole.Developer);
            var goal = Kernel.CreateGoal(objective, [task]);
            Kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            Kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
                "worker", Root, 0, StewardCaseGHarness.WorkerResult, "", Clock.UtcNow, WorkerResultPresent: true));
            Kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "done");
            Assert.True(Kernel.BeginGoalAcceptanceVerification(goal.Id, "gate started"));
            return goal;
        }

        internal void MakeGoalsQuiet() => Clock.Advance(TimeSpan.FromMinutes(31));

        internal void OpenTrigger(Goal goal)
        {
            Assert.Equal("pending", Triggers.Observe(Assert.Single(OpenTriggerDetector.Detect(goal, Clock.UtcNow))).Status);
            Kernel.RecordGoalPolicyDecision(goal.Id, "Recent activity");
        }

        internal Dictionary<string, (string TaskId, string Status, string Outcome)> ReadCaseGRows()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = TriggerPath,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT goal_id, task_id, status, outcome FROM steward_triggers WHERE kind = $kind";
            command.Parameters.AddWithValue("$kind", nameof(ConductorStewardTriggerKind.VerifyingWithoutLiveGate));
            using var reader = command.ExecuteReader();
            var rows = new Dictionary<string, (string TaskId, string Status, string Outcome)>();
            while (reader.Read())
                rows.Add(reader.GetString(0), (reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            return rows;
        }

        public void Dispose()
        {
            Host.Stop();
            Directory.Delete(Root, recursive: true);
        }
    }
}
