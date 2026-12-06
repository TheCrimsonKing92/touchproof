namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GroupedGateDetail
{
    internal static string Bound(string value)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        return singleLine.Length <= 256 ? singleLine : singleLine[..256];
    }
}
