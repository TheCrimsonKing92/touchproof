namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductEventRecordingLossReporter(TextWriter? output = null)
{
    internal static ConductEventRecordingLossReporter Shared { get; } = new();

    internal void ReportOnce(ConductEventLogWriter writer, Exception failure)
    {
        if (!writer.TryClaimRecordingLossReport())
            return;

        try
        {
            var message = failure.Message.Replace('\r', ' ').Replace('\n', ' ');
            (output ?? Console.Error).WriteLine($"CONDUCT_EVENT_RECORDING_LOST path={writer.CurrentPath} error={message}");
        }
        catch (Exception)
        {
            // A failed diagnostic must not interrupt the gate or its remaining cohort members.
        }
    }
}
