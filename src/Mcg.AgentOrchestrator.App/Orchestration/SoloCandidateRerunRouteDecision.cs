using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloCandidateRerunRouteDecision
{
    internal enum Outcome { Baseline, Route }
    internal sealed record Result(Outcome Outcome, AttributedFailure? Failure);
    internal sealed record FailureRow(string Check, string Identity, string Message, string Feedback);

    private static readonly Result Baseline = new(Outcome.Baseline, null);

    internal static Result Decide(Goal goal, SoloAcceptanceConsumptionContext? context, string indexPath, DateTimeOffset now)
    {
        try
        {
            if (goal.LatestAcceptanceFailure?.SoloFailureReceipt is not { } receipt ||
                SoloAcceptanceFailureReceiptReader.ReadReproducedFailures(goal, context) is not { Count: > 0 } failures)
                return Baseline;

            // The census reader tolerates corrupt lines. Here a skipped line could hide another goal's failure.
            var records = new List<AcceptanceFailingTestIndexRecord>();
            foreach (var line in SharedJsonlFile.ReadLines(indexPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (JsonSerializer.Deserialize<AcceptanceFailingTestIndexRecord>(line, JsonSerializerOptions.Web) is not
                    { ContractVersion: AcceptanceFailingTestIndex.ContractVersion } record ||
                    string.IsNullOrWhiteSpace(record.Kind) || string.IsNullOrWhiteSpace(record.GoalId) ||
                    record.RecordedAt == default)
                    return Baseline;
                records.Add(record);
            }

            foreach (var failure in failures)
            {
                var fingerprint = AcceptanceFailingTestIndex.ComputeMessageFingerprint(failure.Message);
                if (fingerprint is null || records.Any(row =>
                        row.Kind == AcceptanceFailingTestIndexKinds.GateFailure && row.TestIdentity == failure.Identity &&
                        string.IsNullOrWhiteSpace(row.MessageFingerprint)) || !records.Any(row =>
                        row.Kind == AcceptanceFailingTestIndexKinds.GateFailure && row.GoalId == receipt.GoalId &&
                        row.GateAttemptId == receipt.AttemptId && row.CandidateSha == receipt.CandidateSha &&
                        row.CheckName == failure.Check && row.TestIdentity == failure.Identity &&
                        row.MessageFingerprint == fingerprint) ||
                    AcceptanceFailingTestIndex.HasCrossGoalOccurrence(records, receipt.GoalId, failure.Identity,
                        fingerprint, now, ApparatusRedGate.DefaultCrossGoalWindow))
                    return Baseline;
            }

            var names = failures.Select(row => row.Identity).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var detail = string.Join(Environment.NewLine, failures.Select(row =>
                $"reproduced {row.Identity}: {row.Feedback}"));
            return new(Outcome.Route, new AttributedFailure("solo", receipt.AttemptId, receipt.CandidateSha, names, detail));
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return Baseline;
        }
    }
}

// Keep proof, artifact and attempt validation shared with the normal solo receipt consumer.
internal static partial class SoloAcceptanceFailureReceiptReader
{
    internal static IReadOnlyList<SoloCandidateRerunRouteDecision.FailureRow>? ReadReproducedFailures(
        Goal goal, SoloAcceptanceConsumptionContext? context)
    {
        var (receipt, proof, reason) = ReadProof(goal, context, retainUnresolvedIdentities: true);
        if (receipt is null || proof is null || reason.Length != 0)
            return null;

        var failures = new List<SoloCandidateRerunRouteDecision.FailureRow>();
        var checks = proof.Checks.Select(item => item.Check).ToArray();
        foreach (var item in proof.Checks)
        {
            var check = item.Check;
            if (SoloCoveredCheckInheritance.CoveredChecks(check, checks) is not null) continue;
            if (!Usable(check) || check.Passed || check.Advisory || check.TestResultIsExplicitCrossAttemptReuse ||
                check.TestResultAttemptId != receipt.AttemptId || check.FailingTestIdentities is not { Count: > 0 } identities)
                return null;

            // A lane rerun proves repetition even when the same test also fails on main.
            if (check.FailingTestAttributions?.Any(attr => attr.Origin == AcceptanceTestFailureOrigin.Inherited) == true)
                return null;

            var confirmed = AcceptanceLaneRerunAttributionReader.ReadConfirmedFailures(check, receipt.GoalId,
                receipt.CandidateSha, receipt.MainSha, receipt.AttemptId);
            var rows = ReadRows(item, receipt.ResultsRoot).ValidateRows();
            foreach (var identity in identities)
            {
                var rerun = check.FailingTestAttributions?.SingleOrDefault(attr => attr.TestIdentity == identity)?.CandidateRerun;
                if (rerun is null)
                {
                    if (!confirmed.Any(row => row.TestIdentity == identity)) return null;
                }
                else if (rerun is not { Outcome: "Failed", Error: null } || string.IsNullOrWhiteSpace(rerun.ReceiptPointer) ||
                    !item.CandidateReruns.TryGetValue(identity, out var artifact) ||
                    ReadExactRow(ReadTrx(artifact, receipt.ResultsRoot), identity)?.Value.Outcome != "Failed")
                    return null;

                var failed = rows.First(row => row.Key == identity && row.Value.Outcome == "Failed");
                var message = failed.Value.Message;
                if (string.IsNullOrWhiteSpace(identity) || AcceptanceSyntheticFixtureRowClassifier.IsSyntheticIdentity(identity) ||
                    string.IsNullOrWhiteSpace(message)) return null;
                failures.Add(new(check.Name, identity, message, RepairFeedback(failed)));
            }
        }
        return failures;
    }
}
