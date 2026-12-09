using System.Globalization;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleRefreshTimings(TimeProvider clock, OwnerConsoleProcessIoSampler? io = null)
{
    private static readonly string[] Loaders = ["board", "gate-progress", "gate-motion", "latest-tick",
        "decisions", "lifecycle-tail", "landed-today", "activity", "board-fill-mode", "render"];
    private readonly object _sync = new();
    private readonly long[] _calls = new long[Loaders.Length];
    private readonly long[] _ticks = new long[Loaders.Length];
    private readonly ulong[] _bytesRead = new ulong[Loaders.Length];
    private readonly ulong[] _bytesWritten = new ulong[Loaders.Length];
    private readonly OwnerConsoleProcessIoSampler _io = io ?? new();
    private long _decisionSnapshotsLoaded;
    internal OwnerConsoleRefreshTriggerCounts Triggers { get; } = new();

    internal void AddGoalSnapshotsLoaded(int count) => Interlocked.Add(ref _decisionSnapshotsLoaded, count);

    internal string Line(long goalSnapshotsLoaded)
    {
        var decisions = Interlocked.Read(ref _decisionSnapshotsLoaded);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Detail()} {Triggers.Detail()} goal-snapshots-loaded={goalSnapshotsLoaded + decisions} decision-snapshots-loaded={decisions}");
    }

    internal T Time<T>(string loader, Func<T> action)
    {
        var index = Index(loader);
        var before = _io.Sample();
        var started = clock.GetTimestamp();
        try { return action(); }
        finally { Record(index, clock.GetTimestamp() - started, before, _io.Sample()); }
    }

    internal async Task<T> TimeAsync<T>(string loader, Func<Task<T>> action)
    {
        var index = Index(loader);
        var before = _io.Sample();
        var started = clock.GetTimestamp();
        try { return await action().ConfigureAwait(false); }
        finally { Record(index, clock.GetTimestamp() - started, before, _io.Sample()); }
    }

    internal string Detail()
    {
        lock (_sync)
            return string.Join(" ", Loaders.Select((loader, index) =>
            {
                var attribution = loader == "render" ? "file+console" : "file";
                var milliseconds = (long)((decimal)_ticks[index] * 1000 / clock.TimestampFrequency);
                return string.Create(CultureInfo.InvariantCulture,
                    $"{loader}={_calls[index]}/{milliseconds}ms {loader}-{attribution}-read={_bytesRead[index]}B {loader}-{attribution}-write={_bytesWritten[index]}B");
            }));
    }

    private static int Index(string loader)
    {
        var index = Array.IndexOf(Loaders, loader);
        return index >= 0 ? index : throw new ArgumentOutOfRangeException(nameof(loader), loader, "Unknown refresh loader.");
    }

    private void Record(int index, long ticks, (ulong Read, ulong Write)? before, (ulong Read, ulong Write)? after)
    {
        lock (_sync)
        {
            _calls[index]++;
            _ticks[index] += ticks;
            if (before is not { } start || after is not { } end) return;
            if (end.Read >= start.Read) _bytesRead[index] += end.Read - start.Read;
            if (end.Write >= start.Write) _bytesWritten[index] += end.Write - start.Write;
        }
    }
}
