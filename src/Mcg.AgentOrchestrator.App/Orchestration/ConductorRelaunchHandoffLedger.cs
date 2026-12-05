namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorRelaunchHandoffLedger(string conductEventsLogPath)
{
    internal IReadOnlyList<DateTimeOffset> Read()
    {
        var handoffs = new List<DateTimeOffset>();
        try
        {
            foreach (var path in ConductEventLogGenerations.NewestFirst(conductEventsLogPath))
            {
                foreach (var line in ConductEventLogGenerations.ReadFileLines(path))
                {
                    // ConductorContinuitySupervisor.cs:517 emits the successor-ready LOOP_HANDOFF attempt= event;
                    // is appended to this conduct-events log. Scheduled/draining events prove no handoff.
                    if (line.Contains("LOOP_HANDOFF attempt=", StringComparison.Ordinal) &&
                        ConductEventsLogTail.ParseLine(line) is { } row &&
                        row.Detail.StartsWith("LOOP_HANDOFF attempt=", StringComparison.Ordinal)) handoffs.Add(row.At);
                }
                if (handoffs.Count != 0) return handoffs;
            }
            return handoffs;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
