using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal abstract record AcceptanceFlakeLandingDecision
{
    internal sealed record Land(string AttemptId, string CandidateSha, IReadOnlyList<string> TestIdentities)
        : AcceptanceFlakeLandingDecision
    {
        internal string OutcomeDescription =>
            $"passed-with-flakes: {string.Join(", ", TestIdentities)} | gate {AttemptId} | candidate {CandidateSha}";

        internal string CensusReceiptId => $"{AttemptId}/{CandidateSha}";
    }

    internal sealed record Refuse(string Reason, IReadOnlyList<string> StabilizationCandidates)
        : AcceptanceFlakeLandingDecision;
}

internal static class AcceptanceFlakeLandingPolicy
{
    internal const int MaximumDistinctFlakesPerGate = 5;
    internal const int RecurrenceThreshold = 3;
    internal const int RecurrenceWindowGateCompletions = 10;
    internal const string CensusRecoveryPending = "Landed flake census recording is pending recovery.";
    private const string MergeBaseEvidencePrefix = "focused identity was green at merge-base ";
    private const string CensusOperation = "conductor:flake-landing-census";

    internal static AcceptanceFlakeLandingDecision Evaluate(
        string goalId, AcceptanceVerificationSummary acceptance, ApparatusRedGateReading? reading,
        IReadOnlyList<AcceptanceFailingTestIndexRecord> census)
    {
        if (acceptance.Passed || string.IsNullOrWhiteSpace(acceptance.AttemptId) ||
            string.IsNullOrWhiteSpace(acceptance.BranchHeadSha) ||
            acceptance is { RequiresSoloFailureReceipt: true, SoloFailureReceipt: null } ||
            reading is not { EveryFailedCheckHasTestIdentities: true, CandidateChangeEvidenceComplete: true,
                ChangedPaths.Count: > 0, WithinAttemptRerunExplained: false } ||
            reading.AssemblyCleanupFailures is { Count: > 0 })
            return new AcceptanceFlakeLandingDecision.Refuse("Incomplete gate failure or candidate evidence.", []);

        var checks = acceptance.RequiredUnmetCriteria;
        var knownFailures = acceptance.UnmetCriteria.Where(check => !check.Passed)
            .Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
        if (checks.Count == 0 || checks.Select(check => check.Name).Distinct(StringComparer.Ordinal).Count() != checks.Count ||
            (acceptance.FailedChecks ?? []).Concat(reading.FailedCheckNames).Any(name => !knownFailures.Contains(name)))
            return new AcceptanceFlakeLandingDecision.Refuse("The required checks do not explain the gate failure.", []);

        var observed = reading.FailingTests.ToLookup(test => (test.CheckName, test.TestIdentity));
        var expected = new HashSet<(string Name, string Identity)>();
        string? mergeBase = null;
        foreach (var check in checks)
        {
            if (string.IsNullOrWhiteSpace(check.Name) || check.FailingTestIdentities is not { Count: > 0 } identities ||
                identities.Any(string.IsNullOrWhiteSpace) || check.FailingTestAttributions is not { Count: > 0 } attributions ||
                check.NormalizedTestResultWriteFailure is not null ||
                check.FailureCauseEvidence is { Cause: not AcceptanceFailureCause.NotClassified } ||
                acceptance.CheckAttributions?.Any(attribution => attribution.CheckName == check.Name &&
                    attribution.Cause != AcceptanceFailureCause.NotClassified) == true ||
                check.FailureClassification is not (null or AcceptanceShardCompletionPredicates.FailingTrx) ||
                check.CompletionDecision is { } completion &&
                    (completion.Passed || completion.TimedOut ||
                        completion.FailedPredicate != AcceptanceShardCompletionPredicates.FailingTrx) ||
                !identities.ToHashSet(StringComparer.Ordinal).SetEquals(attributions.Select(test => test.TestIdentity)))
                return new AcceptanceFlakeLandingDecision.Refuse($"Incomplete failing-test evidence for {check.Name}.", []);

            var byIdentity = attributions.ToLookup(test => test.TestIdentity, StringComparer.Ordinal);
            foreach (var identity in identities.Distinct(StringComparer.Ordinal))
            {
                var key = (check.Name, identity);
                expected.Add(key);
                var test = observed[key].Count() == 1 ? observed[key].Single() : null;
                var attribution = byIdentity[identity].Count() == 1 ? byIdentity[identity].Single() : null;
                var baseline = ReadMergeBase(attribution);
                if (baseline is null || (mergeBase is not null && mergeBase != baseline) ||
                    (acceptance.SoloFailureReceipt is { } receipt &&
                        (receipt.GoalId != goalId || receipt.CandidateSha != acceptance.BranchHeadSha ||
                            receipt.MainSha != acceptance.MainHeadSha || receipt.AttemptId != acceptance.AttemptId ||
                            receipt.BaselineSha != baseline || receipt.CaptureError is not null)) ||
                    test is not { CandidateRerunPassed: true, CandidateRerunFailed: false, CandidateRerunNotExecuted: false,
                        ConfirmedLaneFailure: null, InsideChangedPaths: false, ReferencedChangedTypes.Count: 0,
                        ResolvedSourcePaths.Count: > 0 } ||
                    test.BaselineAttribution != attribution ||
                    ApparatusRedClassifier.MessageNamesCandidatePath(test.FailureMessage, reading.ChangedPaths))
                    return new AcceptanceFlakeLandingDecision.Refuse($"Disqualified failing test {identity}.", []);

                mergeBase = baseline;
            }
        }

        if (!expected.SetEquals(observed.Select(group => group.Key)))
            return new AcceptanceFlakeLandingDecision.Refuse("The gate reading contains unexplained failures.", []);

        var flakes = expected.Select(test => test.Identity).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (flakes.Length > MaximumDistinctFlakesPerGate)
            return new AcceptanceFlakeLandingDecision.Refuse($"The gate exceeds the {MaximumDistinctFlakesPerGate}-test flake limit.", flakes);

        return EvaluateRecurrence(goalId, acceptance.AttemptId, acceptance.BranchHeadSha, flakes, census);
    }

    internal static string? ReadMergeBase(AcceptanceTestFailureAttribution? attribution)
    {
        // The attribution planner emits this proof only from a passed focused run at the selected merge base.
        if (attribution is not { Origin: AcceptanceTestFailureOrigin.UnconfirmedIntroduced,
            CandidateRerun: { Outcome: "Passed", Error: null } rerun } ||
            string.IsNullOrWhiteSpace(rerun.ReceiptPointer) ||
            attribution.Evidence?.StartsWith(MergeBaseEvidencePrefix, StringComparison.Ordinal) != true)
            return null;

        var revision = attribution.Evidence[MergeBaseEvidencePrefix.Length..];
        return revision.Length == 40 && revision.All(char.IsAsciiHexDigit) ? revision : null;
    }

    private static AcceptanceFlakeLandingDecision EvaluateRecurrence(
        string goalId, string attemptId, string candidateSha, string[] flakes,
        IReadOnlyList<AcceptanceFailingTestIndexRecord> census)
    {
        var completions = census.Where(row => row.Kind == AcceptanceFailingTestIndexKinds.GateCompleted)
            .GroupBy(row => (row.GoalId, row.GateAttemptId))
            .Select(rows => rows.OrderBy(row => row.RecordedAt).ToArray()).ToArray();
        var current = completions.SingleOrDefault(rows => rows[0].GoalId == goalId && rows[0].GateAttemptId == attemptId);
        var currentIdentities = flakes.ToHashSet(StringComparer.Ordinal);
        if (current is null || current.Any(row => row.CandidateSha != candidateSha ||
            row.CandidateRerunPassedTests is null || !currentIdentities.SetEquals(row.CandidateRerunPassedTests)))
            return new AcceptanceFlakeLandingDecision.Refuse("The current completion has no matching census evidence.", []);

        var knownAttempts = completions.Select(rows => (rows[0].GoalId, rows[0].GateAttemptId)).ToHashSet();
        var cutoff = current[0].RecordedAt;
        var positions = new Dictionary<AcceptanceFailingTestIndexRecord, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < census.Count; i++)
            positions.TryAdd(census[i], i);
        var currentPosition = positions[current[0]];
        bool PrecedesCurrent(AcceptanceFailingTestIndexRecord row) =>
            row.RecordedAt < cutoff || row.RecordedAt == cutoff && positions[row] < currentPosition;

        var prior = completions.Where(rows => rows != current && PrecedesCurrent(rows[0]))
            .Select(rows => new HistoricalCompletion(rows[0].RecordedAt, positions[rows[0]],
                rows.SelectMany(row => row.CandidateRerunPassedTests ?? []).ToArray(),
                MaxAttempts: 1, UnknownPasses: rows.Any(row => row.CandidateRerunPassedTests is null)))
            .Concat(census.Where(row => row.Kind == AcceptanceFailingTestIndexKinds.GateFailure &&
                    PrecedesCurrent(row) && !knownAttempts.Contains((row.GoalId, row.GateAttemptId)))
                .GroupBy(row => (row.GoalId, row.CandidateSha, row.RecordedAt))
                .Select(rows =>
                {
                    var passes = rows.Where(row => row.EvidenceKind == ApparatusRedClassifier.CandidateRerunEvidenceKind).ToArray();
                    var ambiguous = rows.Key.RecordedAt == default || string.IsNullOrWhiteSpace(rows.Key.CandidateSha) ||
                        rows.Any(row => !string.IsNullOrWhiteSpace(row.GateAttemptId)) ||
                        rows.GroupBy(row => (row.CheckName, row.TestIdentity)).Any(group => group.Count() > 1);
                    return new HistoricalCompletion(rows.Key.RecordedAt, positions[rows.First()],
                        passes.Select(row => row.TestIdentity!).ToArray(), ambiguous ? rows.Count() : 1,
                        UnknownPasses: passes.Any(row => string.IsNullOrWhiteSpace(row.TestIdentity)));
                }))
            .OrderByDescending(completion => completion.RecordedAt)
            .ThenByDescending(completion => completion.Position)
            .Take(RecurrenceWindowGateCompletions).ToArray();
        var recurrent = flakes.Where(identity => prior.Sum(completion => completion.UnknownPasses ? completion.MaxAttempts :
            Math.Min(completion.MaxAttempts, completion.PassedTests.Count(test => test == identity))) >= RecurrenceThreshold).ToArray();
        return recurrent.Length == 0
            ? new AcceptanceFlakeLandingDecision.Land(attemptId, candidateSha, flakes)
            : new AcceptanceFlakeLandingDecision.Refuse(
                $"The recurrence limit is {RecurrenceThreshold} passes in {RecurrenceWindowGateCompletions} previous completions.", recurrent);
    }

    private sealed record HistoricalCompletion(
        DateTimeOffset RecordedAt, int Position, IReadOnlyList<string> PassedTests, int MaxAttempts, bool UnknownPasses);

    internal static AcceptanceFlakeLandingDecision.Land? EvaluateForLanding(
        string goalId, AcceptanceVerificationSummary acceptance, ApparatusRedGateReading? reading,
        AcceptanceFailingTestIndex? index)
    {
        if (index is null || reading is null)
            return null;

        var decision = Evaluate(goalId, acceptance, reading, index.Read());
        if (decision is AcceptanceFlakeLandingDecision.Refuse { StabilizationCandidates.Count: > 0 } refusal)
            Console.WriteLine($"Acceptance flake exemption refused for {acceptance.AttemptId}: {refusal.Reason} Stabilization candidates: {string.Join(", ", refusal.StabilizationCandidates)}.");
        return decision as AcceptanceFlakeLandingDecision.Land;
    }

    internal static AcceptanceVerificationSummary AsPassed(AcceptanceVerificationSummary acceptance) =>
        acceptance with { Passed = true, UnmetCriteria = acceptance.AdvisoryUnmetCriteria, FailedChecks = [], FailureDetail = null };

    internal static AcceptanceFlakeLandingDecision.Land? ReadApprovedExemption(
        GoalOperationJournalSummary journal, string? candidateSha, string? mainSha) =>
        GoalOperationJournal.NewestAcceptanceOutcomeForCandidate(journal, candidateSha, mainSha) is
        {
            Status: GoalOperationStatus.Completed, AcceptanceOutcome: "gate-passed",
            OperationInstanceId: { Length: > 0 } attemptId, BranchHeadSha: { Length: > 0 } approvedSha,
            FlakeTestIdentities: { Count: > 0 } identities
        } ? new(attemptId, approvedSha, identities) : null;

    internal static string RecordPublishedLanding(
        AcceptanceFailingTestIndex index, string executionDirectory, Goal goal,
        LandingResult landing, Func<DateTimeOffset> utcNow)
    {
        if (!landing.MainAdvanced ||
            GoalOperationJournal.TryGetLatestLandingIntent(GoalOperationJournal.Read(executionDirectory, goal.Id)) is not
                { MergeCommitSha: var publishedSha, FlakeExemption: { } exemption } ||
            publishedSha != landing.MergeCommitSha)
            return "";

        var recorded = RecordLanding(index, executionDirectory, goal, exemption, utcNow());
        return $" ({exemption.OutcomeDescription})" + (recorded ? "" : $" {CensusRecoveryPending}");
    }

    private static bool RecordLanding(
        AcceptanceFailingTestIndex index, string executionDirectory, Goal goal,
        AcceptanceFlakeLandingDecision.Land decision, DateTimeOffset now)
    {
        var records = decision.TestIdentities.Select(identity => new AcceptanceFailingTestIndexRecord(
            AcceptanceFailingTestIndex.ContractVersion, AcceptanceFailingTestIndexKinds.FlakeLanded, goal.Id.Value, now,
            CandidateSha: decision.CandidateSha, TestIdentity: identity, GateAttemptId: decision.AttemptId)).ToArray();
        if (!index.TryAppend(records, now))
            return false;

        try
        {
            GoalOperationJournal.Completed(executionDirectory, goal, CensusOperation,
                decision.OutcomeDescription, operationInstanceId: decision.CensusReceiptId);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The census rows can be replayed safely if acknowledgement fails.
            return false;
        }
    }

    internal static ConductorAdvanceOutcome.Held HoldForCensusRecovery(GoalLifecycleState state) =>
        new ConductorAdvanceOutcome.Held(state, CensusRecoveryPending)
        {
            Decision = new PolicyDecisionRecord("flake-landing-census", "Hold", 1,
                "census-recovery-pending", CensusRecoveryPending, [new PolicyDecisionFact("censusRecoveryComplete", "false")])
        };

    internal static bool RecoverLandingCensus(
        AcceptanceFailingTestIndex index, string executionDirectory, Goal goal,
        GoalOperationJournalSummary journal, string? mainRevision,
        Func<string, IReadOnlyList<string>, GitCli.GitResult> gitRunner, DateTimeOffset now)
    {
        var recorded = journal.Entries.Where(entry => entry.Operation == CensusOperation &&
            entry.Status == GoalOperationStatus.Completed).Select(entry => entry.OperationInstanceId).ToHashSet();
        foreach (var intent in GoalOperationJournal.ReadLandingIntents(journal, goal.Id, GoalWorktrees.BranchName(goal.Id)))
        {
            if (intent.FlakeExemption is not { } decision || recorded.Contains(decision.CensusReceiptId))
                continue;
            if (string.IsNullOrWhiteSpace(mainRevision))
                return false;

            // Bind recovery to the published merge from the intent even after the goal ref moves.
            var ancestry = gitRunner(executionDirectory, ["merge-base", "--is-ancestor", intent.MergeCommitSha, mainRevision]);
            if (ancestry is { ExitCode: 1, ProcessStarted: true, DrainTimedOut: false } &&
                string.IsNullOrWhiteSpace(ancestry.Error))
                continue;
            if (!ancestry.Succeeded &&
                intent.MergeCommitSha != GoalOperationJournal.TryGetLatestLandingIntent(journal)?.MergeCommitSha)
            {
                // A tombstone can follow a recovered publication, so only skip a missing object.
                var lookup = gitRunner(executionDirectory, ["cat-file", "-e", intent.MergeCommitSha]);
                if (lookup is { ExitCode: 1, ProcessStarted: true, DrainTimedOut: false } &&
                    string.IsNullOrWhiteSpace(lookup.Error))
                    continue;
            }
            if (!ancestry.Succeeded || !RecordLanding(index, executionDirectory, goal, decision, now))
                return false;

            recorded.Add(decision.CensusReceiptId);
            Console.WriteLine(decision.OutcomeDescription);
        }
        return true;
    }
}
