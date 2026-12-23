namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerConsoleGateFormatter
{
    internal static string Remaining(int seconds) => OwnerConsoleGateEstimate.Remaining(seconds);

    internal static string TimeText(OwnerConsoleGateProgress gate) => OwnerConsoleGateEstimate.TimeText(gate);

    internal static string SelectionCountText(OwnerConsoleGateProgress gate, OwnerConsoleGateEstimate estimate) => gate.Selection switch
    {
        { Full: true } => "full gate " + estimate.Count,
        { Full: false } => estimate.Count + " selected",
        _ => estimate.Count
    };

    internal static string ReasonSuffix(OwnerConsoleGateProgress gate) =>
        gate.Selection?.ShortReason is { Length: > 0 } reason ? " (" + reason + ")" : "";
    internal static string ProgressLine(OwnerConsoleGateProgress gate)
    {
        if (!gate.ScheduleKnown) return "scheduled total unknown; ETA unknown (lane plan unavailable)";
        if (!gate.HasEta) return "ETA unknown";
        var fraction = Math.Clamp(gate.Fraction, 0, 1);
        var cells = (int)Math.Floor(fraction * 10);
        return $"[{new string('#', cells)}{new string('-', 10 - cells)}] estimate {(int)Math.Floor(fraction * 100)}%  {TimeText(gate)}";
    }

    internal static string StatusSegment(OwnerConsoleGateProgress gate, bool compact = false)
    {
        if (gate.AcceptanceOccupants is { Count: > 0 } occupants)
            return "gate: " + string.Join("; ", occupants.Select(occupant => OccupantStatus(occupant, compact)));
        if (gate.AcceptanceOccupants is not null && gate.Live) return IdleStatus(gate);
        if (gate.ConcurrentRuns is { Count: > 1 } runs)
            return compact ? $"gate: {runs.Count} live runs: {StatusRun(runs[0], true)}" + (runs.Any(run => run.Failing) && !runs[0].Failing ? " FAILING" : "") :
                $"gate: {runs.Count} live runs: " + string.Join("; ", runs.Select(run => StatusRun(run, false)));
        if (!gate.Live && gate.FinishedAt is { } finished)
        {
            var outcome = gate.Participation ?? gate.FinalOutcome ?? "finished";
            if (gate.FinalOutcome is { } final && final != outcome && final != "ejected") outcome += " (" + final + ")";
            var age = gate.FinishedAge is { } elapsed ? $"{(int)elapsed.TotalMinutes}m ago" : finished.ToString("O");
            return "gate: " + outcome + (gate.FinalOutcome == "ejected" ? ", ejected " : ", finished ") + age;
        }
        if (!gate.Live) return gate.Participation is { } participation ? "gate: " + participation :
            IdleStatus(gate);
        return "gate: " + StatusRun(gate, compact);
    }

    private static string OccupantStatus(OwnerConsoleAcceptanceOccupant occupant, bool compact) =>
        occupant.Progress is { } progress ? StatusRun(progress, compact) :
        occupant.LaneProgress is { HasEta: true } lanes ? occupant.Header + ", " + TimeText(lanes) : occupant.Header;

    private static string IdleStatus(OwnerConsoleGateProgress gate) =>
        "gate: idle" + (gate.IdleAge is { } age ? $" {(int)age.TotalMinutes}m" : "");

    private static string StatusRun(OwnerConsoleGateProgress gate, bool compact)
    {
        var estimate = new OwnerConsoleGateEstimate(gate);
        var limit = compact ? 1 : 3;
        var members = string.Join("+", gate.Members.Take(limit).Select(member => member.Id[..Math.Min(4, member.Id.Length)]));
        if (gate.Members.Count > limit) members += $" +{gate.Members.Count - limit} more members";
        var elapsed = compact ? "" : estimate.ElapsedFallback;
        var failure = gate.Failing ? " FAILING" : "";
        return $"{gate.Kind} {members} {estimate.Count} {estimate.Estimate}{elapsed}{failure}";
    }

    internal static string RunLine(OwnerConsoleGateProgress gate, bool shortIdentity = false)
    {
        var estimate = new OwnerConsoleGateEstimate(gate);
        return $"{gate.Kind} {string.Join('+', gate.Members.Select(member => member.Id[..Math.Min(8, member.Id.Length)]))} " +
            $"{(gate.Failing ? "failing" : "running")} {SelectionCountText(gate, estimate)} " +
            estimate.Estimate + ReasonSuffix(gate) +
            (shortIdentity ? ShortIdentity(gate) : Identity(gate));
    }

    internal static string CountText(OwnerConsoleGateProgress gate) => new OwnerConsoleGateEstimate(gate).Count;

    internal static string Identity(OwnerConsoleGateProgress gate) => gate.ExecutionId is null ? "" : " [" + gate.ExecutionId + "]";

    internal static string ShortIdentity(OwnerConsoleGateProgress gate) => gate.ExecutionId is null ? "" :
        " [" + gate.ExecutionId[..Math.Min(8, gate.ExecutionId.Length)] + "]";

    internal static IReadOnlyList<string> Lines(OwnerConsoleGateProgress? gate) => OwnerConsoleGateLayout.Lines(gate, OwnerConsoleEpicFormatter.DefaultWidth, false);

    internal static string LaneLine(OwnerConsoleGateLane lane)
    {
        if (lane.State == OwnerConsoleGateLaneState.Skipped) return $"- {lane.Name} skipped: {lane.SkipReason}";
        var marker = Marker(lane);
        var median = lane.MedianSeconds is { } seconds ? $"{seconds:0.#}s" + (lane.IsEstimate ? " estimate" : "") : "?";
        var quiet = lane.State == OwnerConsoleGateLaneState.Running && lane.QuietSeconds is > 300
            ? $" quiet {(int)(lane.QuietSeconds.Value / 60)}m" : "";
        var outcome = lane.State == OwnerConsoleGateLaneState.Done ? lane.Outcome is "passed" or "failed" ? lane.Outcome : "done" : "";
        var name = lane.IsAttribution ? AttributionName(lane) : lane.Name;
        return $"{marker} {name} {(int)lane.Elapsed.TotalSeconds}s / {median} {lane.Location} {outcome}".TrimEnd() + quiet;
    }

    internal static char Marker(OwnerConsoleGateLane lane) => lane.State switch
    {
        OwnerConsoleGateLaneState.Running => '>', OwnerConsoleGateLaneState.Queued => '.',
        OwnerConsoleGateLaneState.Skipped => '-', OwnerConsoleGateLaneState.Planned => '?',
        OwnerConsoleGateLaneState.Cached => '=', OwnerConsoleGateLaneState.Done => lane.Outcome switch
        { "passed" => '+', "failed" => 'x', _ => '*' },
        _ => throw new ArgumentOutOfRangeException(nameof(lane))
    };

    internal static string AttributionName(OwnerConsoleGateLane lane)
    {
        if (lane.EvidenceKind == "member-reproduction" || !string.IsNullOrWhiteSpace(lane.ReproductionMemberId))
        {
            var member = lane.ReproductionMemberId ?? "unknown";
            return $"reproduction {member[..Math.Min(8, member.Length)]}: " +
                (lane.ReproductionResult ?? (lane.State == OwnerConsoleGateLaneState.Running ? "running" : lane.Outcome));
        }
        var target = lane.Target ?? lane.Name;
        var prefix = target.StartsWith("reviewer focused evidence: ", StringComparison.Ordinal)
            ? "reviewer focused evidence: " : "reviewer mapped project evidence: ";
        return "confirming failure: " + (target.StartsWith(prefix, StringComparison.Ordinal) ? target[prefix.Length..] : target);
    }
}
