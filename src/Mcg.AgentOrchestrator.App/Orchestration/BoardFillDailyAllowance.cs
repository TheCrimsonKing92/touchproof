namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillDailyAllowance
{
    internal static int Count(IEnumerable<BoardFillDraftRound> rounds, DateTimeOffset now) =>
        rounds.Count(round => round.Outcome == "draft" && round.StartedAt.UtcDateTime.Date == now.UtcDateTime.Date &&
            !(round.Filings ?? []).Any(attempt => attempt.Terminal &&
                attempt.Reason is "not-fileable:backlog-changed" or "not-fileable:dependency-changed"));
}
