using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record RemoteExecutorOccupancyEntry(string ExecutorId, int Gate, int FocusedEvidence,
    int Shadow, int Screening, int Unclassified, string State)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MainVerification { get; init; }
}

// An advisory snapshot for diagnostics and offer sizing. Claiming owns allocation.
internal static class RemoteExecutorOccupancyCensus
{
    private static readonly int ClaimClassCount = Enum.GetValues<RemoteExecutorClaimClass>().Length;

    internal static IReadOnlyList<RemoteExecutorOccupancyEntry> Take(string root,
        IEnumerable<(string ExecutorId, string State)> executors, Func<int, DateTimeOffset?>? startTimeOf = null) =>
        executors.Select(executor => Count(executor.ExecutorId, executor.State,
            RemoteExecutorOccupancy.LiveMarkers(root, executor.ExecutorId, startTimeOf))).ToArray();

    internal static IReadOnlyList<int> TakeGateFreeSlots(string root,
        IEnumerable<(string ExecutorId, int ConfiguredSlots)> executors, Func<int, DateTimeOffset?>? startTimeOf = null) =>
        executors.Select(executor =>
        {
            try
            {
                var markers = RemoteExecutorOccupancy.LiveMarkers(root, executor.ExecutorId, startTimeOf,
                    requireReadableDirectory: true);
                var counts = Count(executor.ExecutorId, "", markers);
                // Gate claims can preempt or outrank shadow work.
                return Math.Max(0, executor.ConfiguredSlots - counts.Gate - counts.FocusedEvidence -
                    counts.Screening - counts.MainVerification - counts.Unclassified);
            }
            catch (Exception) { return 0; }
        }).ToArray();

    private static RemoteExecutorOccupancyEntry Count(string executorId, string state,
        IReadOnlyList<(string Attempt, string? Class)> markers)
    {
        var counts = new int[ClaimClassCount];
        var unclassified = 0;
        foreach (var marker in markers)
        {
            if (Enum.TryParse<RemoteExecutorClaimClass>(marker.Class, true, out var claimClass) &&
                Enum.IsDefined(claimClass) && string.Equals(marker.Class, claimClass.ToString(), StringComparison.OrdinalIgnoreCase))
                counts[(int)claimClass]++;
            else if (marker.Attempt.StartsWith("screening-", StringComparison.Ordinal))
                counts[(int)RemoteExecutorClaimClass.Screening]++;
            else
                unclassified++;
        }
        return new(executorId, counts[(int)RemoteExecutorClaimClass.Gate], counts[(int)RemoteExecutorClaimClass.FocusedEvidence],
            counts[(int)RemoteExecutorClaimClass.Shadow], counts[(int)RemoteExecutorClaimClass.Screening], unclassified, state)
        {
            MainVerification = counts[(int)RemoteExecutorClaimClass.MainVerification]
        };
    }

    internal static string Reason(IReadOnlyList<RemoteExecutorOccupancyEntry> entries) =>
        "no-idle-slot" + string.Concat(entries.Select(entry =>
            $" {entry.ExecutorId}=gate:{entry.Gate},focused-evidence:{entry.FocusedEvidence},shadow:{entry.Shadow}," +
            $"screening:{entry.Screening},unclassified:{entry.Unclassified}," +
            (entry.MainVerification > 0 ? $"main-verification:{entry.MainVerification}," : "") +
            $"state:{entry.State}"));
}
