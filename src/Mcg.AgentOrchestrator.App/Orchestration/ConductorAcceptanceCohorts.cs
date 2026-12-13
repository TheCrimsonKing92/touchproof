using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorAcceptanceCohortSelection(
    IReadOnlyList<GateReadyCandidateProjection> Members)
{
    internal IReadOnlyList<AcceptanceCohortMemberBinding> BindMembers(Func<GoalId, int?>? briefVersion = null) =>
        Members.Select(member => new AcceptanceCohortMemberBinding(
            member.GoalId,
            member.BranchRevision,
            member.CandidateRevision,
            member.LandingPaths,
            member.ResourceKeys,
            member.ChangeRiskTier,
            member.AutoPromotionDisposition,
            member.MergeEvidence.Status.ToString(),
            member.MergeEvidence.Reason.ToString(), briefVersion?.Invoke(member.GoalId))).ToArray();
}

internal sealed record ConductorAcceptanceCohortGateFault(
    string MemberPairKey,
    IReadOnlySet<string> MemberGoalIds,
    string PairFingerprint,
    Exception Fault)
{
    internal string FaultType => Fault.GetType().Name;

    internal string Message => BoundFaultMessage(Fault.Message);

    private static string BoundFaultMessage(string value)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        return singleLine.Length <= 256 ? singleLine : singleLine[..256];
    }
}

internal sealed partial class ConductorDriver
{
    private readonly ConcurrentDictionary<string, ConductorAcceptanceCohortGateFault> _cohortGateFaults =
        new(StringComparer.Ordinal);
    private readonly object _cohortGateRegistrationSync = new();

    private int _cohortGateSweepCount;
    internal int CohortGateSweepCount => Volatile.Read(ref _cohortGateSweepCount);
    internal void SweepCompletedCohortGateRuns()
    {
        Interlocked.Increment(ref _cohortGateSweepCount);
        ObserveOwnedGroupedGateAttempts();
        foreach (var pair in _cohortGateRuns)
        {
            if (!pair.Value.Completion.Task.IsCompleted ||
                !_cohortGateRuns.TryRemove(pair.Key, out var completed))
                continue;
            ObserveCohortGateCompletion(pair.Key, completed);
        }
        RestoreRunningGroupedGateAttempts();
    }

    private bool TryGetActiveCohortGateRun(
        IReadOnlySet<string> candidateMemberGoalIds,
        out CohortGateRun? activeRun)
    {
        activeRun = _cohortGateRuns
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value)
            .FirstOrDefault(run =>
                !run.Completion.Task.IsCompleted &&
                candidateMemberGoalIds.Overlaps(run.MemberGoalIds));
        return activeRun is not null;
    }

    private bool TryRegisterCohortGateRun(
        string memberPairKey,
        CohortGateRun run,
        out CohortGateRun? blockingRun,
        Action? afterSweepForTests = null)
    {
        lock (_cohortGateRegistrationSync)
        {
            while (true)
            {
                SweepCompletedCohortGateRuns();
                afterSweepForTests?.Invoke();
                afterSweepForTests = null;
                if (TryGetActiveCohortGateRun(run.MemberGoalIds, out blockingRun))
                {
                    return false;
                }

                if (_cohortGateRuns.TryAdd(memberPairKey, run))
                {
                    blockingRun = null;
                    return true;
                }

                if (!_cohortGateRuns.TryGetValue(memberPairKey, out var incumbent) ||
                    incumbent.Completion.Task.IsCompleted)
                {
                    continue;
                }

                throw new InvalidOperationException(
                    $"Cohort gate registration for '{memberPairKey}' lost ownership without an active overlapping run.");
            }
        }
    }

    internal IReadOnlySet<string> GetActiveCohortGateMemberGoalIds(
        Action<IReadOnlySet<string>, string>? observeActiveRun = null)
    {
        SweepCompletedCohortGateRuns();
        var activeRuns = _cohortGateRuns.Values
            .Where(run => !run.Completion.Task.IsCompleted)
            .OrderBy(run => run.PairFingerprint, StringComparer.Ordinal)
            .ToArray();
        foreach (var run in activeRuns)
        {
            observeActiveRun?.Invoke(run.MemberGoalIds, FormatCohortGateInFlightDetail(run, _utcNow()));
        }

        return activeRuns
            .SelectMany(run => run.MemberGoalIds)
            .ToHashSet(StringComparer.Ordinal);
    }

    internal bool TryRegisterCohortGateRunForTests(
        ConductorAcceptanceCohortSelection selection,
        TaskCompletionSource completion,
        Action? afterSweep = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(completion);
        var run = new CohortGateRun(
            _utcNow(),
            selection.Members.Select(member => member.GoalId.Value).ToHashSet(StringComparer.Ordinal),
            GroupedPairFingerprint.Compute(selection.Members[0], selection.Members[1]),
            completion);
        return TryRegisterCohortGateRun(CohortGateMemberPairKey(selection), run, out _, afterSweep);
    }

    private static string FormatCohortGateInFlightDetail(CohortGateRun run, DateTimeOffset now) =>
        $"outcome=inflight owner={string.Join('+', run.MemberGoalIds.OrderBy(id => id, StringComparer.Ordinal))} " +
        $"fingerprint={run.PairFingerprint} elapsed_ms={Math.Max(0L, (long)(now - run.StartedAt).TotalMilliseconds)}";

    // Observe background gate faults without rethrowing into the conduct tick.
    private void ObserveCohortGateCompletion(string memberPairKey, CohortGateRun run)
    {
        if (run.Completion.Task.Exception is { } aggregate)
        {
            var faults = memberPairKey.StartsWith("train:", StringComparison.Ordinal)
                ? _trainGateFaults
                : _cohortGateFaults;
            faults[memberPairKey] = new ConductorAcceptanceCohortGateFault(
                memberPairKey,
                run.MemberGoalIds,
                run.PairFingerprint,
                aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate);
        }
    }

    // Publishes an already-completed gate run for grouped admission tests.
    internal void PublishCompletedCohortGateRunForTests(
        ConductorAcceptanceCohortSelection selection,
        Exception? fault)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (fault is null)
        {
            completion.SetResult();
        }
        else
        {
            completion.SetException(fault);
        }

        _cohortGateRuns[CohortGateMemberPairKey(selection)] = new CohortGateRun(
            _utcNow(),
            selection.Members.Select(member => member.GoalId.Value).ToHashSet(StringComparer.Ordinal),
            GroupedPairFingerprint.Compute(selection.Members[0], selection.Members[1]),
            completion);
    }
}
