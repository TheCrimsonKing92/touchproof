using System.ComponentModel;
using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class WorkspaceReleaseRemoval
{
    private static readonly TimeSpan MaxRetryBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    internal sealed record StartedProcess(int ProcessId, Process Handle);

    internal static void Remove(string directory, IReadOnlyList<StartedProcess> started) =>
        Remove(directory, started, MaxRetryBudget, afterFailedAttempt: null);

    internal static void Remove(
        string directory,
        IReadOnlyList<StartedProcess> started,
        TimeSpan retryBudget,
        Action<int, IOException>? afterFailedAttempt)
    {
        if (retryBudget <= TimeSpan.Zero || retryBudget > MaxRetryBudget)
            throw new ArgumentOutOfRangeException(nameof(retryBudget));

        var fullPath = Path.GetFullPath(directory);
        var timer = Stopwatch.StartNew();
        var attempt = 0;
        IOException lastFailure;
        do
        {
            try
            {
                Directory.Delete(fullPath, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xFFFF) is 32 or 33)
            {
                lastFailure = error;
                afterFailedAttempt?.Invoke(++attempt, error);
            }

            var remaining = retryBudget - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            Thread.Sleep(remaining < RetryDelay ? remaining : RetryDelay);
        } while (timer.Elapsed < retryBudget);

        var startedStates = started.Count == 0 ? "started none" : string.Join("; ", started.Select(DescribeStarted));
        var holders = DescribeHolders(fullPath);
        throw new IOException(
            $"Workspace directory '{fullPath}' remained in use after the removal retry budget. {holders}; {startedStates}.",
            lastFailure);
    }

    private static string DescribeHolders(string fullPath)
    {
        BuildLockAttribution attribution;
        try
        {
            attribution = LockAttribution.Attribute(fullPath, ownershipHint: fullPath, phase: "test-cleanup", operation: "remove-workspace");
        }
        catch (Exception error)
        {
            return $"attribution failed: {error.GetType().Name}: {error.Message}";
        }

        if (attribution.Holders.Count == 0) return $"holders none source={attribution.Source}";

        return string.Join("; ", attribution.Holders.Select(holder =>
            $"holder image={ReadImageName(holder)} pid={holder.ProcessId?.ToString() ?? "unknown"} " +
            $"name={holder.ProcessName ?? "unknown"} source={attribution.Source}"));
    }

    private static string ReadImageName(BuildLockHolder holder)
    {
        if (holder.ProcessId is int id)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                return process.ProcessName;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The process can exit or become inaccessible after attribution.
            }
        }

        return holder.ProcessName ?? "unknown";
    }

    private static string DescribeStarted(StartedProcess started)
    {
        string exited;
        try
        {
            exited = started.Handle.HasExited ? "true" : "false";
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            exited = "unknown";
        }

        return $"started pid={started.ProcessId} exited={exited}";
    }
}
