using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CliStartupSweepOutcomeLog
{
    internal const string FileName = "orphan-sweep-outcomes.log";

    internal static void Append(string directory, OrphanWorktreeSweepOutcome outcome)
    {
        try
        {
            using var writer = new StringWriter();
            OrphanWorktreeSweepOutcome.Write(outcome, writer);
            var line = writer.ToString();
            if (line.Length == 0) return;
            var path = Path.GetFullPath(Path.Combine(directory, FileName));
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)));
            using var mutex = new Mutex(false, "mcg-orphan-sweep-log-" + key);
            var acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(200)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return;
                Directory.CreateDirectory(directory);
                LogRotation.RotateNumbered(path, 1_048_576, keep: 8).ThrowOnFailure();
                File.AppendAllText(path, line);
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
        // Diagnostic logging must never fail a command or fall back to its console streams.
        catch { }
    }
}
