namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleGateEstimate
{
    internal OwnerConsoleGateEstimate(OwnerConsoleGateProgress gate)
    {
        Tally = OwnerConsoleGateCount.Of(gate);
        ScheduleKnown = gate.ScheduleKnown;
        Count = ScheduleKnown ? $"lanes {Tally.Done}/{Tally.Total}" : "schedule unknown";
        Estimate = gate.HasEta ? "ETA " + Duration(gate) : "ETA unknown";
        ElapsedFallback = gate.HasEta ? "" : $" elapsed {(int)gate.Elapsed.TotalMinutes}m";
    }

    internal OwnerConsoleGateCount Tally { get; }
    internal bool ScheduleKnown { get; }
    internal string Count { get; }
    internal string Estimate { get; }
    internal string ElapsedFallback { get; }

    internal static OwnerConsoleGateProgress? Resolve(OwnerConsoleGateProgress? observed, string goalId)
    {
        var member = observed?.ForMember(goalId);
        if (observed is not { Live: true } || member is not { Live: true } ||
            observed.ConcurrentRuns is { Count: > 1 } || member.ConcurrentRuns is { Count: > 1 } ||
            ReferenceEquals(observed, member) ||
            !observed.Members.Any(item => OwnerConsoleGateProgress.MemberMatches(item.Id, goalId)))
            return member;

        // Use the primary execution's data and retain the selected goal's surrounding context.
        return observed with
        {
            OtherLiveGates = member.OtherLiveGates,
            MemberViews = member.MemberViews,
            Executions = member.Executions,
            HostActivity = member.HostActivity,
            Ended = member.Ended,
            EvidenceEnded = member.EvidenceEnded
        };
    }

    internal static string TimeText(OwnerConsoleGateProgress gate) => gate.HasEta ? Duration(gate) : "ETA unknown";

    internal static string Remaining(int seconds) => seconds is > 0 and < 60 ? "~<1m" : $"~{(int)Math.Ceiling(seconds / 60d)}m";

    private static string Duration(OwnerConsoleGateProgress gate) =>
        gate.Live && gate.OverrunSeconds is { } seconds ? "over estimate by " + Overrun(seconds) :
        Remaining(gate.RemainingSeconds) + " left";

    private static string Overrun(int seconds) => seconds < 60 ? "<1m" : $"{seconds / 60}m";
}
