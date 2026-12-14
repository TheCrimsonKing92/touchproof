using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateLandingsRemoteLanes
{
    internal sealed record Result(IReadOnlyDictionary<string, GateLandingsReport.Remote> ByGoal, GateLandingsReport.Remote Fleet);

    internal static Result Join(IEnumerable<RemoteExecutorHealthRecord> records,
        IEnumerable<(string Id, string[] Members, DateTimeOffset? StartedAt)> attempts,
        IReadOnlyDictionary<string, DateTimeOffset?> landedAtByGoal)
    {
        var attemptsById = attempts.ToDictionary(attempt => attempt.Id, StringComparer.Ordinal);
        var byGoal = landedAtByGoal.Keys.ToDictionary(id => id, _ => new Allocation(), StringComparer.Ordinal);
        var fleet = new Allocation();

        foreach (var record in records)
        {
            var cpuSeconds = record.RemoteTestHostCpuSeconds;
            if (record.GateAttemptId is { } attemptId && attemptsById.TryGetValue(attemptId, out var attempt))
            {
                var includedMembers = 0;
                foreach (var memberId in attempt.Members)
                {
                    if (!landedAtByGoal.TryGetValue(memberId, out var memberLandedAt) ||
                        !GateLandingsReport.ThroughLanding(attempt.StartedAt, memberLandedAt)) continue;
                    byGoal[memberId].Add(1d / attempt.Members.Length, cpuSeconds);
                    includedMembers++;
                }

                // Count each ledger row once in the fleet, using only its included shares.
                if (includedMembers > 0)
                    fleet.Add((double)includedMembers / attempt.Members.Length, cpuSeconds);
            }
            else if (record.GoalId is { } id && landedAtByGoal.TryGetValue(id, out var landedAt) &&
                GateLandingsReport.ThroughLanding(record.ObservedAt, landedAt))
            {
                byGoal[id].Add(1, cpuSeconds);
                fleet.Add(1, cpuSeconds);
            }
        }

        return new(byGoal.ToDictionary(pair => pair.Key, pair => pair.Value.ToRemote(), StringComparer.Ordinal),
            fleet.ToRemote());
    }

    private sealed class Allocation
    {
        private double _recordCount;
        private double _cpuSeconds;
        private int _unknownCpuRecords;

        internal void Add(double share, double? cpuSeconds)
        {
            _recordCount += share;
            if (cpuSeconds is { } measured)
                _cpuSeconds += measured * share;
            else
                _unknownCpuRecords++;
        }

        internal GateLandingsReport.Remote ToRemote() =>
            new(_recordCount, new(_unknownCpuRecords == 0 ? _cpuSeconds : null, _unknownCpuRecords));
    }
}
