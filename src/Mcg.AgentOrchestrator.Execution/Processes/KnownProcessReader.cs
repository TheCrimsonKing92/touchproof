using System.Runtime.CompilerServices;
using static Mcg.AgentOrchestrator.Infrastructure.WindowsNativeProcessInspection;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct KnownProcessIdentity(string? ImageName = null, DateTimeOffset? StartedAt = null);

internal static class KnownProcessReader
{
    private static readonly AsyncLocal<StrongBox<int>?> SnapshotCount = new();

    internal static ProcessInspectionResult Read(
        IEnumerable<int> processIds,
        IReadOnlyDictionary<int, KnownProcessIdentity>? expected = null) =>
        Read(processIds, ReadOne, expected);

    internal static ProcessInspectionResult Read(
        IEnumerable<int> processIds,
        Func<ProcessInspectionSeed, ProcessInspectionRecord> readOne,
        IReadOnlyDictionary<int, KnownProcessIdentity>? expected = null)
    {
        var records = new Dictionary<int, ProcessInspectionRecord>();
        foreach (var processId in processIds.Where(id => id > 0).Distinct())
        {
            var record = readOne(new ProcessInspectionSeed(processId, 0, string.Empty));
            if (record.Status == ProcessInspectionStatus.Available &&
                expected is not null && expected.TryGetValue(processId, out var identity) &&
                IdentityMismatch(record, identity))
            {
                record = record with { Status = ProcessInspectionStatus.DeadOrRecycled, CommandLine = null };
            }

            records.Add(processId, record);
        }

        return ProcessInspectionResult.Success(records);
    }

    private static bool IdentityMismatch(ProcessInspectionRecord record, KnownProcessIdentity expected)
    {
        var expectedName = Path.GetFileNameWithoutExtension(expected.ImageName);
        return (!string.IsNullOrWhiteSpace(expectedName) && !string.IsNullOrWhiteSpace(record.Name) &&
                !string.Equals(expectedName, record.Name, StringComparison.OrdinalIgnoreCase)) ||
               (expected.StartedAt is { } expectedStart && record.StartedAt is { } observedStart &&
                expectedStart != observedStart);
    }

    // The scope counts snapshot attempts in the caller's execution context.
    internal static SnapshotCountScope BeginSnapshotCount() => new();

    internal static void RecordSnapshot()
    {
        if (SnapshotCount.Value is { } count)
            Interlocked.Increment(ref count.Value);
    }

    internal sealed class SnapshotCountScope : IDisposable
    {
        private readonly StrongBox<int>? _previous = SnapshotCount.Value;
        private readonly StrongBox<int> _count = new();

        internal SnapshotCountScope() => SnapshotCount.Value = _count;

        internal int Count => Volatile.Read(ref _count.Value);

        public void Dispose() => SnapshotCount.Value = _previous;
    }
}
