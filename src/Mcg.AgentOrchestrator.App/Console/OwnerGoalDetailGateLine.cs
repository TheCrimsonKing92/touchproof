namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerGoalDetailGateLine
{
    internal static string Text(OwnerConsoleGateProgress gate)
    {
        var members = gate.Members.Count;
        var text = $"{gate.Kind}, {members} {(members == 1 ? "member" : "members")}";
        if (gate.Selection is { } selection) text += ", " + selection.Label;
        if (!gate.Live && gate.Participation is not null) text += ", " + gate.Participation;
        else
        {
            var estimate = new OwnerConsoleGateEstimate(gate);
            text += ", " + estimate.Count;
            if (estimate.ScheduleKnown) text += $", {estimate.Tally.Failed} failed";
            if (gate.Failing) text += ", failing";
            text += ", " + estimate.Estimate;
        }
        return text + OwnerConsoleGateFormatter.ShortIdentity(gate) + " (g opens the gate view)";
    }
}
