using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// One instance belongs to one acceptance attempt; its lane claims are atomic across concurrent shards.
internal sealed class AcceptanceLaneTestFailureRerun
{
    private const string SkippedNotDotnetTest = "not-dotnet-test";
    private const string SkippedNoFailingTestIdentities = "no-failing-test-identities";
    private static readonly ConditionalWeakTable<AcceptanceAttemptExecutionOwner, AcceptanceLaneTestFailureRerun> Attempts = new();
    private readonly ConcurrentDictionary<string, byte> _reranLanes = new(StringComparer.Ordinal);
    private readonly AcceptanceLaneFlakeLedger? _ledger;
    private readonly string _goalId;
    private readonly string _attemptId;
    private readonly string _candidateTreeSha;
    private readonly Action<string> _emit;

    internal AcceptanceLaneTestFailureRerun(
        AcceptanceLaneFlakeLedger? ledger = null,
        string goalId = "",
        string attemptId = "",
        string candidateTreeSha = "",
        Action<string>? emit = null)
    {
        _ledger = ledger;
        _goalId = goalId;
        _attemptId = attemptId;
        _candidateTreeSha = candidateTreeSha;
        _emit = emit ?? (line => { Console.WriteLine(line); Console.Out.Flush(); });
    }

    internal static AcceptanceLaneTestFailureRerun? ForGateLane(
        AcceptanceAttemptExecutionOwner? attempt, AcceptancePartitionVerdictCache? cache, string worktreePath,
        AcceptanceManifestCheck check, AcceptanceCheckResult firstRun)
    {
        // Focused selections have their own invocation budget. Infrastructure partitions need
        // the attempt provenance supplied by their cache.
        if (attempt is null || firstRun.Passed || (cache is null &&
            (check.IsFocusedEvidenceSelection || GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _))))
        {
            return null;
        }

        return Attempts.GetValue(attempt, owner => new AcceptanceLaneTestFailureRerun(new AcceptanceLaneFlakeLedger(worktreePath),
            cache?.GoalId ?? owner.Identity.GoalId, cache?.AttemptId ?? owner.Identity.AttemptId,
            cache?.CandidateTreeSha ?? owner.Identity.CandidateTreeSha));
    }

    internal async Task<AcceptanceCheckResult> RunAsync(
        AcceptanceManifestCheck check,
        AcceptanceCheckResult firstRun,
        Func<AcceptanceManifestCheck, Task<AcceptanceCheckResult>> rerunLane,
        Func<AcceptanceCheckResult, string> invocationId,
        bool sharedApparatusInvalidated = false,
        CancellationToken cancellationToken = default)
    {
        var decision = firstRun.CompletionDecision;
        var failingIdentities = firstRun.FailingTestIdentities ?? [];
        if (firstRun.Passed || sharedApparatusInvalidated || cancellationToken.IsCancellationRequested ||
            decision?.FailedPredicate is not (AcceptanceShardCompletionPredicates.FailingTrx or
                AcceptanceShardCompletionPredicates.IncompleteExecution) ||
            (decision.FailedPredicate == AcceptanceShardCompletionPredicates.IncompleteExecution &&
             !AcceptanceIncompleteShortfallExplanation.IsExplained(decision, failingIdentities, firstRun.TestResultPaths)))
        {
            return firstRun;
        }

        var skipReason = !check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) ? SkippedNotDotnetTest :
            failingIdentities.Count == 0 ? SkippedNoFailingTestIdentities : null;
        if (skipReason is not null)
        {
            _emit($"LANE_RERUN_SKIPPED lane=\"{check.Name.ReplaceLineEndings(" ")}\" reason={skipReason}");
            return firstRun;
        }

        if (!_reranLanes.TryAdd(check.Name, 0))
        {
            return firstRun;
        }

        var plan = AcceptanceLaneRerunNarrowing.Select(check, failingIdentities);
        var rerun = await rerunLane(AcceptanceLaneRerunNarrowing.BuildRerunCheck(check, plan)).ConfigureAwait(false);
        var passed = AcceptanceLaneRerunNarrowing.Passed(plan, rerun);
        var outcome = passed ? AcceptanceLaneRerunEvidence.Flake : AcceptanceLaneRerunEvidence.ConfirmedFailure;
        var mode = AcceptanceLaneRerunNarrowing.ModeText(plan);
        var evidence = new AcceptanceLaneRerunEvidence(
            invocationId(firstRun), firstRun.TestResultPaths?.ToArray() ?? [],
            failingIdentities.ToArray(), decision.FailedPredicate,
            invocationId(rerun), rerun.TestResultPaths?.ToArray() ?? [],
            rerun.FailingTestIdentities?.ToArray() ?? [], rerun.CompletionDecision?.FailedPredicate, outcome);
        var result = AcceptanceLaneRerunNarrowing.ComposeResult(plan, firstRun, rerun, passed) with
        {
            LaneRerun = evidence,
            ResultSummary = AcceptanceDotnetBuildPhase.PrefixResultSummary(
                $"lane rerun: first_run=failed({evidence.FirstPredicate}) rerun={(rerun.Passed ? "passed" : "failed")} outcome={outcome} {mode}",
                rerun.ResultSummary)
        };

        try
        {
            _ledger?.Append(AcceptanceLaneFlakeRow.FromEvidence(
                _goalId, _attemptId, check.Name, _candidateTreeSha, evidence, DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            _emit($"LANE_FLAKE_LEDGER_WRITE_FAILED lane=\"{check.Name}\" error={ex.Message.ReplaceLineEndings(" ")}");
        }

        _emit($"LANE_RERUN lane=\"{check.Name}\" outcome={outcome} first_invocation={evidence.FirstInvocationId} rerun_invocation={evidence.RerunInvocationId} {mode}");
        return result;
    }
}
