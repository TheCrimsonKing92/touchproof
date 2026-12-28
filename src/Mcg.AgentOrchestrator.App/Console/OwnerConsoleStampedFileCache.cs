using System.Security.Cryptography;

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
            if (!stamp.Unstable && _held is { } cached && cached.Stamp == stamp)
                return cached.Value;

            _held = null;
            // Keep the pre-read stamp so a write during the read invalidates the next lookup.
            var value = read(path);
            _held = (stamp, value);
            return value;
        }
    }

    private readonly record struct FileStamp(
        bool Exists, long Length, DateTime LastWriteUtc, DateTime CreationUtc,
        string? ContentHash = null, bool Unstable = false)
    {
        private const int FingerprintLimitBytes = 16 * 1024;

        internal static FileStamp Capture(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return default;

            var stamp = new FileStamp(true, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
            if (stamp.Length > FingerprintLimitBytes)
                return stamp;

            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[(int)stamp.Length + 1];
                var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (count != stamp.Length)
                    return stamp with { Unstable = true };

                return stamp with { ContentHash = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, count))) };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Let the reader decide the outcome and retry capture on the next lookup.
                return stamp with { Unstable = true };
            }
        }
    }
}
