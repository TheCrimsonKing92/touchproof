using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliTimingLogWriter
{
    internal static void Append<T>(string directory, T record)
    {
        // Callers contain all errors, including mutex creation, serialization and rotation.
        var path = Path.GetFullPath(Path.Combine(directory, "cli-timing.jsonl"));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "mcg-cli-timing-" + key);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(200)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return;
            var line = JsonSerializer.Serialize(record) + Environment.NewLine;
            Directory.CreateDirectory(directory);
            var rotation = LogRotation.RotateTimestamped(path, 1_048_576, static () => DateTimeOffset.UtcNow,
                keep: 8, continueOnPruneDeleteFailure: true);
            // A failed deletion of an expired archive still allows the timing record to be written.
            if (rotation.ArchivePath is null)
                rotation.ThrowOnFailure();
            File.AppendAllText(path, line);
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }
}
