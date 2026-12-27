using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

internal static class BoardFillReadyItems
{
    internal static readonly DateTimeOffset Now = new(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
    internal static BacklogItem Item(char id = 'a') => new(new string(id, 32), "Ready", "Build the receipt",
        BacklogItemStatus.Open, Now, Now, null);
}
