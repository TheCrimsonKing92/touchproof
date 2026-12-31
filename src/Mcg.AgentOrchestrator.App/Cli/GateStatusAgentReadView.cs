using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateStatusAgentReadView
{
    internal static string Render(IReadOnlyList<GateHeartbeatStatus> statuses,
        DateTimeOffset observedAt, TimeProvider? time = null, int remoteWaits = 0,
        GateStatusLiveAttemptDetail.Snapshot? liveAttempts = null)
    {
        var verdicts = statuses.Select(status => GateLivenessVerdict.Classify(status, observedAt)).ToArray();
        var running = verdicts.Count(verdict => verdict.Liveness == GateLiveness.Running);
        var stalled = verdicts.Count(verdict => verdict.Liveness == GateLiveness.Stalled);
        var slots = statuses.Select((status, index) =>
        {
            var snapshot = status.IsAvailable ? status.Snapshot : null;
            return new
            {
                slot = status.SlotIndex,
                goal = string.IsNullOrWhiteSpace(snapshot?.GoalId) ? null : snapshot.GoalId,
                phase = snapshot?.Phase,
                state = snapshot?.State,
                target = snapshot?.CurrentTarget,
                elapsedSeconds = snapshot is null ? null : Seconds(status.HeartbeatAge is null
                    ? TimeSpan.Zero : snapshot.LastObservedAt - snapshot.StartedAt),
                childPid = snapshot?.ChildPid,
                heartbeatAgeSeconds = snapshot is null ? null : Seconds(status.HeartbeatAge),
                idleSeconds = snapshot is null ? null : Seconds(status.IdleDuration),
                outputBytes = snapshot?.OutputBytes,
                verdict = verdicts[index].Label
            };
        }).ToArray();
        var attempts = liveAttempts ?? GateStatusLiveAttemptDetail.Snapshot.Empty;
        foreach (var row in attempts.Rows)
        {
            if (row.Verdict == GateLiveness.Running)
                running++;
            else
                stalled++;
        }
        var host = new Dictionary<string, object>
        {
            ["verdict"] = GateHostVerdict.Label(running, stalled, remoteWaits),
            ["running"] = running,
            ["stalled"] = stalled,
            ["slots"] = statuses.Count
        };
        if (remoteWaits > 0)
            host["remoteWaits"] = remoteWaits;
        if (attempts.Rows.Count > 0)
            host["liveAttempts"] = attempts.Rows.Count;

        var payload = new Dictionary<string, object>
        {
            ["slots"] = slots,
            ["liveAttempts"] = attempts.Rows.Select(row => new
            {
                row.Kind,
                members = row.Members.Split(','),
                row.AttemptId,
                row.Target,
                heartbeatAgeSeconds = Seconds(row.Age),
                verdict = row.Verdict.ToString().ToUpperInvariant()
            }).ToArray()
        };
        if (attempts.Notices.Count > 0)
            payload["liveAttemptNotices"] = attempts.Notices;
        payload["host"] = host;
        return AgentReadEnvelope.Serialize(AgentReadEnvelope.GateStatusSchema, AgentReadEnvelope.GateStatusSchemaVersion,
            payload, new JsonSerializerOptions(JsonSerializerDefaults.Web), time);
    }

    private static double? Seconds(TimeSpan? duration) =>
        duration is null ? null : Math.Round(Math.Max(0, duration.Value.TotalSeconds), 3);
}
