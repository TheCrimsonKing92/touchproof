using System.Globalization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorJudgeSuspensionEvent
{
    internal const string Kind = "judge-panel";
    internal const string Token = "JUDGE_SUSPENDED";

    internal static bool IsAtCap(PanelJudgeHealth health) =>
        health.State == PanelJudgeHealthState.Suspended &&
        ConductorJudgePanelBudgets.SuspensionCooldown(health.SuspensionCount) ==
            ConductorJudgePanelBudgets.SuspensionCooldownCap;

    internal static string EventId(PanelJudgeHealth health) =>
        $"judge-suspended-{health.Judge}-{health.SuspensionEpisode}";

    internal static string Detail(PanelJudgeHealth health)
    {
        var minutes = (long)ConductorJudgePanelBudgets.SuspensionCooldown(health.SuspensionCount).TotalMinutes;
        var since = health.SuspendedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "none";
        return FormattableString.Invariant(
            $"{Token} judge={health.Judge} suspensions={health.SuspensionCount} cooldown-minutes={minutes} since={since}");
    }
}
