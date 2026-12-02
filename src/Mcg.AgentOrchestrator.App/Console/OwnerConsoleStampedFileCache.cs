namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleStampedFileCache<T>(string path, Func<string, T> read)
{
    private readonly object _gate = new();
    private (FileStamp Stamp, T Value)? _held;

    internal T Get()
    {
        lock (_gate)
        {
            var stamp = FileStamp.Capture(path);
            if (_held is { } cached && cached.Stamp == stamp)
                return cached.Value;

            _held = null;
            // Keep the pre-read stamp so a write during the read invalidates the next lookup.
            var value = read(path);
            _held = (stamp, value);
            return value;
        }
    }

    private readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteUtc, DateTime CreationUtc)
    {
        internal static FileStamp Capture(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(true, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : default;
        }
    }
}
