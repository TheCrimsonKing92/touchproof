using System.Runtime.CompilerServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class CostGoalOutcomeSweep(
    string orchestratorDirectory,
    CostGoalOutcomeStore store,
    Func<(BacklogStore Backlog, ConductEventLogWriter Events)> openStores,
    Func<GoalId, string?> resolveLandedHomeCommit,
    Func<IEnumerable<(string Commit, DateTimeOffset At)>>? readAdoptions,
    Func<string, string, bool> containsCommit,
    Action<string> reportFailure,
    Func<IReadOnlyList<TickStepObservation>>? readTicks = null,
    Func<WorkerUsageSampleSource>? readWorkerUsage = null,
    Func<string, DateTimeOffset?>? readLandedAt = null,
    Func<string, string[], IReadOnlyDictionary<string, bool>>? readAncestryBatch = null,
    Func<EscapedFailureOutcomeSampleSource>? readEscapedFailures = null,
    string? conductEventsLogPath = null,
    Func<GoalId, string?>? readBrief = null)
{
    private static readonly ConditionalWeakTable<ConductorBatchLoop, CostGoalOutcomeSweep> TickSweeps = new();
    private readonly object runGate = new();
    private readonly Dictionary<GoalId, string> reportedFailures = new();
    private readonly Dictionary<(string Ancestor, string Commit), bool> ancestry = new();
    private (BacklogStore Backlog, ConductEventLogWriter Events)? stores;

    internal CostGoalOutcomeGateLedgerReader GateLedger { get; } = new(orchestratorDirectory);

    internal static void UseForTests(ConductorBatchLoop loop, CostGoalOutcomeSweep sweep) => TickSweeps.Add(loop, sweep);

    internal static void ObserveTick(ConductorBatchLoop loop, OrchestratorWorkspace? workspace,
        Func<DateTimeOffset> utcNow, ConductEventLogWriter? events)
    {
        if (workspace is null) return;

        void ReportFailure(string detail) => (events ??= new ConductEventLogWriter(workspace.ConductEventsLogPath))
            .Append("cost-goal-outcome-sweep", null, detail);

        try
        {
            TickSweeps.GetValue(loop, _ => CreateDefault(workspace, ReportFailure)).Run(utcNow);
        }
        catch (Exception ex)
        {
            AdoptedBuildPublicationReporting.Try(
                () => ReportFailure($"COST_GOAL_OUTCOME_SWEEP_FAILED source=tick reason={ex.GetType().Name}"),
                "cost-outcome-tick-sweep");
        }
    }

    internal void Run(Func<DateTimeOffset> utcNow)
    {
        lock (runGate)
        {
            var evaluatedAt = utcNow();
            var goalIds = ReadFiledGoalIds().ToArray();
            var earliest = new Lazy<DateTimeOffset>(() => EarliestOpenFiling(goalIds, evaluatedAt));
            var adoptions = new Lazy<(string Commit, DateTimeOffset At)[]>(() =>
                (conductEventsLogPath is null ? readAdoptions!() : ReadAdoptions(conductEventsLogPath, earliest.Value))
                .Where(adoption => adoption.At <= evaluatedAt).Distinct().OrderBy(adoption => adoption.At).ToArray());
            var gates = new Lazy<OutcomeGateObservation[]>(() => GateLedger.Read(evaluatedAt));
            var ticks = new Lazy<IReadOnlyList<TickStepObservation>>(() => conductEventsLogPath is null
                ? readTicks?.Invoke() ?? [] : TickStepLedgerReader.Read(conductEventsLogPath, earliest.Value));
            var workerUsage = new Lazy<WorkerUsageSampleSource?>(() => readWorkerUsage?.Invoke());
            var escapedFailures = new Lazy<EscapedFailureOutcomeSampleSource?>(() => readEscapedFailures?.Invoke());
            foreach (var goalId in goalIds)
            {
                try
                {
                    store.WithGoalLock(goalId,
                        () => SweepGoal(goalId, evaluatedAt, adoptions, gates, ticks, workerUsage, escapedFailures));
                    reportedFailures.Remove(goalId);
                }
                catch (Exception ex)
                {
                    var failure = $"{ex.GetType().Name}: {ex.Message}";
                    if (reportedFailures.GetValueOrDefault(goalId) != failure && AdoptedBuildPublicationReporting.Try(
                            () => reportFailure($"COST_GOAL_OUTCOME_SWEEP_FAILED goal={goalId} reason={ex.GetType().Name}"),
                            "cost-outcome-goal-sweep"))
                        reportedFailures[goalId] = failure;
                }
            }
        }
    }

    private DateTimeOffset EarliestOpenFiling(IEnumerable<GoalId> goalIds, DateTimeOffset evaluatedAt)
    {
        var earliest = evaluatedAt;
        foreach (var goalId in goalIds)
        {
            try
            {
                if (store.Read(goalId) is { } record && record.FinalVerdicts.Count < record.Filing.Baselines.Count &&
                    record.Filing.FiledAt < earliest)
                    earliest = record.Filing.FiledAt;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // SweepGoal reports unreadable records individually, without blocking the other goals.
            }
        }
        return earliest;
    }

    private bool Contains(string ancestor, string commit)
    {
        if (string.Equals(ancestor, commit, StringComparison.OrdinalIgnoreCase)) return true;
        var pair = (ancestor, commit);
        if (!ancestry.TryGetValue(pair, out var contained))
            ancestry[pair] = contained = containsCommit(ancestor, commit);
        return contained;
    }

    private void PrefetchAncestry(string ancestor, IEnumerable<string> commits)
    {
        if (readAncestryBatch is null || !IsFullObjectId(ancestor)) return;

        var unknown = commits.Where(commit => !string.Equals(ancestor, commit, StringComparison.OrdinalIgnoreCase) &&
                !ancestry.ContainsKey((ancestor, commit)) && IsFullObjectId(commit))
            .Distinct().ToArray();
        // A walk and validation of non-matches can take two launches.
        if (unknown.Length < 3) return;

        foreach (var (commit, contained) in readAncestryBatch(ancestor, unknown))
            ancestry.Add((ancestor, commit), contained);
    }

    private static bool IsFullObjectId(string revision) =>
        revision.Length is 40 or 64 && revision.All(char.IsAsciiHexDigit);

    private void SweepGoal(GoalId goalId, DateTimeOffset evaluatedAt,
        Lazy<(string Commit, DateTimeOffset At)[]> adoptions, Lazy<OutcomeGateObservation[]> gates,
        Lazy<IReadOnlyList<TickStepObservation>> ticks, Lazy<WorkerUsageSampleSource?> workerUsage,
        Lazy<EscapedFailureOutcomeSampleSource?> escapedFailures)
    {
        var record = store.Read(goalId);
        if (record is null) return;
        var needsRecovery = CostGoalOutcomeBackScore.HasEligibleLine(record);
        // A recorded miss must finish applying its backlog note before its verdict can change.
        var needsClassRescore = readBrief is not null && (record.BacklogNote is null || record.BacklogApplied) &&
            CostGoalOutcomeBackScore.HasFinalWholeGateLine(record);
        var needsRescope = readBrief is not null && CostGoalOutcomeBackScore.HasPendingWholeGateLine(record);
        if (needsRecovery || needsClassRescore || needsRescope)
        {
            var brief = readBrief is not null &&
                (needsClassRescore || needsRescope || CostGoalOutcomeBackScore.HasEligibleLine(record, classlessOnly: true))
                ? readBrief(goalId)
                : null;
            var recovered = needsRecovery ? CostGoalOutcomeBackScore.Recover(record, gates.Value, brief) : record;
            var rescored = needsClassRescore && !string.IsNullOrWhiteSpace(brief)
                ? CostGoalOutcomeBackScore.RescoreOnClass(recovered, gates.Value, brief)
                : recovered;
            var rescoped = needsRescope && !string.IsNullOrWhiteSpace(brief)
                ? CostGoalOutcomeBackScore.Rescope(rescored, gates.Value, brief)
                : rescored;
            if (!ReferenceEquals(rescoped, record))
                store.Write(goalId, record = rescoped);

            // A re-scoped line is evaluated on the next sweep, after its stale result is cleared.
            if (!ReferenceEquals(rescoped, rescored)) return;
        }

        var allFinal = record.FinalVerdicts.Count == record.Filing.Baselines.Count;
        if (allFinal && (record.Adoption is null ||
            record.FinalVerdicts.All(result => record.EmittedLines.Contains(result.LineIndex)) &&
            (record.BacklogNote is null || record.BacklogApplied))) return;

        var adoption = record.Adoption;
        if (adoption is null)
        {
            var landed = resolveLandedHomeCommit(goalId);
            if (string.IsNullOrWhiteSpace(landed)) return;
            PrefetchAncestry(landed, adoptions.Value.Select(candidate => candidate.Commit).TakeWhile(commit =>
                !string.Equals(landed, commit, StringComparison.OrdinalIgnoreCase) &&
                !ancestry.GetValueOrDefault((landed, commit))));
            var first = adoptions.Value.FirstOrDefault(candidate => Contains(landed, candidate.Commit));
            if (first.Commit is null) return;
            adoption = new(landed, first.Commit, first.At);
            store.Write(goalId, record = record with { Adoption = adoption });
        }

        var landedAt = new Lazy<DateTimeOffset?>(() => readLandedAt?.Invoke(adoption.LandedHomeCommit));
        (OutcomeMetricSample Before, OutcomeMetricSample After)? MeasureWorkerUsage(OutcomeMetricLine line) =>
            landedAt.Value is { } timestamp && timestamp <= evaluatedAt
                ? workerUsage.Value?.Measure(line, timestamp, evaluatedAt) : null;

        // A previous pass can have stored finals before a delivery failed. Resume delivery without sampling again.
        var results = allFinal ? record.FinalVerdicts.OrderBy(result => result.LineIndex).ToArray()
            : CostGoalOutcomeVerdict.Evaluate(record,
                record.Filing.Baselines.Any(baseline => CostGoalOutcomeMetric.TickStepName(baseline.Line.Name) is null &&
                    (!CostGoalOutcomeMetric.IsWorkerUsageMetric(baseline.Line.Name) ||
                     CostGoalOutcomeMetric.HasGateSource(baseline.Line.Guard?.Name)))
                    ? gates.Value : [],
                adoption.LandedHomeCommit, Contains, adoption.AdoptedAt, evaluatedAt,
                ticks: record.Filing.Baselines.Any(baseline => CostGoalOutcomeMetric.TickStepName(baseline.Line.Name) is not null)
                    ? ticks.Value : null,
                measureWorkerUsage: MeasureWorkerUsage,
                prefetchAncestry: readAncestryBatch is null ? null : PrefetchAncestry,
                measureEscapedFailures: () => escapedFailures.Value?.Measure(goalId.Value));
        var (backlog, events) = stores ??= openStores();
        CostGoalOutcomeVerdict.Apply(goalId, results, store, backlog, events);
    }

    private IEnumerable<GoalId> ReadFiledGoalIds()
    {
        var directory = Path.Combine(orchestratorDirectory, "cost-goal-outcomes");
        string[] paths;
        try { paths = Directory.GetFiles(directory, "*.json"); }
        catch (DirectoryNotFoundException) { yield break; }
        foreach (var path in paths)
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                yield return new GoalId(id.ToString("N"));
    }

    internal static CostGoalOutcomeSweep CreateDefault(OrchestratorWorkspace workspace, Action<string> reportFailure)
    {
        var directory = workspace.OrchestratorDirectory;
        var landings = new MultiRepositoryLandingRecordStore(directory);
        return new(directory, new CostGoalOutcomeStore(directory),
            () => (new BacklogStore(workspace.BacklogStorePath), new ConductEventLogWriter(workspace.ConductEventsLogPath)),
            goalId =>
            {
                if (landings.ReadLanding(goalId)?.LandedCommits.GetValueOrDefault("default") is { } homeCommit)
                    return homeCommit;
                if (File.Exists(workspace.SqliteStatePath) &&
                    SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                        .ReadPromotionFactAsync(goalId).GetAwaiter().GetResult() is { } promotion)
                    return promotion.PromotedMainRevision;

                var journal = GoalOperationJournal.Read(workspace.ExecutionDirectory, goalId);
                if (GoalOperationJournal.HasRetiredTerminalDisposition(journal)) return null;
                var disposition = GoalOperationJournal.TryGetLatestTerminalDisposition(journal);
                if (disposition is { Kind: GoalTerminalDispositionKind.Landed, IntegrateSha: { } integrateSha })
                    return integrateSha;
                if (!GoalOperationJournal.HasCompletedLandingEvidence(journal)) return null;
                return GoalOperationJournal.TryGetLatestLandingIntent(journal)?.MergeCommitSha ??
                    ReadRecoveredLandingCommit(journal);
            },
            null,
            (ancestor, commit) =>
            {
                var result = GitCli.Run(workspace.ExecutionDirectory, "merge-base", "--is-ancestor", "--", ancestor, commit);
                if (result.ProcessStarted && !result.DrainTimedOut && result.ExitCode is 0 or 1)
                    return result.ExitCode == 0;
                throw new InvalidOperationException($"Unable to check cost goal ancestry for {ancestor} in {commit}.");
            }, reportFailure,
            readWorkerUsage: () => WorkerUsageSampleSource.Read(workspace.SqliteStatePath),
            readLandedAt: commit => WorkerUsageSampleSource.ReadLandedAt(workspace.ExecutionDirectory, commit),
            readAncestryBatch: (ancestor, commits) => ReadGitAncestryBatch(workspace.ExecutionDirectory, ancestor, commits),
            readEscapedFailures: () => EscapedFailureOutcomeSampleSource.Open(workspace.RunEventStorePath),
            conductEventsLogPath: workspace.ConductEventsLogPath,
            readBrief: goalId => File.Exists(workspace.SqliteStatePath)
                ? SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                    .LoadGoalAsync(goalId).GetAwaiter().GetResult()?.Objective
                : null);
    }

    internal static IReadOnlyDictionary<string, bool> ReadGitAncestryBatch(
        string workingDirectory, string ancestor, string[] commits)
    {
        var walk = GitCli.RunWithStandardInput(workingDirectory, GitCli.DefaultTimeoutMilliseconds,
            $"^{ancestor}\n{string.Join('\n', commits)}\n", "rev-list", "--ancestry-path", "--stdin");
        var answers = new Dictionary<string, bool>();
        // Retry unresolved pairs individually, in their original order, so the caller sees
        // the same per-pair failures and can still short-circuit the adoption search.
        if (!walk.ProcessStarted || walk.DrainTimedOut || walk.ExitCode != 0 || walk.Error.Length != 0)
            return answers;

        var descendants = walk.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var commit in commits.Where(descendants.Contains))
            answers.Add(commit, true);

        var remaining = commits.Where(commit => !answers.ContainsKey(commit)).ToArray();
        if (remaining.Length == 0) return answers;

        // rev-list peels tags. Absence is conclusive only when the requested ID itself is a commit.
        var types = GitCli.RunWithStandardInput(workingDirectory, GitCli.DefaultTimeoutMilliseconds,
            $"{ancestor}\n{string.Join('\n', remaining)}\n", "cat-file", "--batch-check=%(objectname) %(objecttype)");
        if (!types.ProcessStarted || types.DrainTimedOut || types.ExitCode != 0 || types.Error.Length != 0)
            return answers;

        var objects = types.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A tag or abbreviation used as the ancestor can denote the same commit as a candidate.
        if (!objects.Contains($"{ancestor} commit")) return answers;
        foreach (var commit in remaining.Where(commit => objects.Contains($"{commit} commit")))
            answers.Add(commit, false);
        return answers;
    }

    private static string? ReadRecoveredLandingCommit(GoalOperationJournalSummary journal)
    {
        // Landing recovery records success before tombstoning its intent. Bind that success to the
        // preceding intent, since a failed publication can also leave a tombstone.
        var sawTombstone = false;
        var sawRecovery = false;
        for (var index = journal.Entries.Count - 1; index >= 0; index--)
        {
            var entry = journal.Entries[index];
            if (entry.Operation == GoalOperationJournal.LandingIntentOperation)
            {
                if (sawTombstone)
                    return sawRecovery && entry.Status == GoalOperationStatus.Completed ? entry.BranchHeadSha : null;
                if (entry.Status != GoalOperationStatus.Failed) return null;
                sawTombstone = true;
            }
            else if (sawTombstone && entry is { Operation: "conductor:landing-recovery", Status: GoalOperationStatus.Completed })
                sawRecovery = true;
        }
        return null;
    }

    internal static IEnumerable<(string Commit, DateTimeOffset At)> ReadAdoptions(string logPath, DateTimeOffset earliest)
    {
        foreach (var path in ConductEventLogGenerations.OldestFirst(logPath, earliest))
            foreach (var line in ConductEventLogGenerations.ReadFileLines(path))
                if (TryParseAdoption(line) is { } adoption) yield return adoption;
    }

    private static (string Commit, DateTimeOffset At)? TryParseAdoption(string line)
    {
        const string prefix = "FLEET_BUILD_ADOPTED commit=";
        if (!line.Contains(prefix, StringComparison.Ordinal)) return null;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("timestamp", out var timestamp) || timestamp.ValueKind != JsonValueKind.String ||
                !timestamp.TryGetDateTimeOffset(out var at) ||
                !root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.String ||
                detail.GetString() is not { } text || !text.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var end = text.IndexOf(' ', prefix.Length);
            var commit = end < 0 ? text[prefix.Length..] : text[prefix.Length..end];
            return commit.Length > 0 ? (commit, at) : null;
        }
        catch (JsonException) { return null; }
    }
}
