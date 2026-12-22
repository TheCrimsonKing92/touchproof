using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class DotnetDiagnosticTool
{
    private const int ReportCharacterLimit = 4 * 1024 * 1024;

    internal sealed record Result(int ExitCode, string Output, bool OutputTruncated);

    internal static string? ResolveDump() => Resolve(ExecutorDiagnosticToolPins.Dump.ExecutableName, "MCG_ORCHESTRATOR_DUMP_TOOL");

    internal static string? ResolveStack() => Resolve(ExecutorDiagnosticToolPins.Stack.ExecutableName, "MCG_ORCHESTRATOR_STACK_TOOL");

    internal static string[] HeapCollectArguments(int pid, string path) =>
        ["collect", "-p", pid.ToString(CultureInfo.InvariantCulture), "-o", path, "--type", "Heap"];

    internal static string[] StackReportArguments(int pid) =>
        ["report", "-p", pid.ToString(CultureInfo.InvariantCulture)];

    private static string? Resolve(string toolName, string overrideVariable)
    {
        var configured = Environment.GetEnvironmentVariable(overrideVariable);
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';')
            : [string.Empty];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, toolName + extension.ToLowerInvariant());
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    internal static async Task<Result> RunAsync(
        string tool, IReadOnlyList<string> arguments, CancellationToken stop,
        bool retainReport = false, Action<HandleListLaunchedProcess>? started = null)
    {
        var info = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        stop.ThrowIfCancellationRequested();
        using var job = OperatingSystem.IsWindows() ? OwnedProcessGroup.CreateContained() : null;
        using var process = job is null ? HandleListProcessLauncher.Start(info) : job.StartRedirectedDirect(info, true);
        using var toolStop = new CancellationTokenSource();
        using var terminate = stop.Register(() =>
        {
            try
            {
                if (job is not null) job.Kill();
                else if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            finally
            {
                // Terminate before cancelled waits can dispose the job and unregister this callback.
                toolStop.Cancel();
            }
        });
        var stdout = DrainAsync(process.StandardOutput, retainReport ? ReportCharacterLimit : 0, toolStop.Token);
        var stderr = DrainAsync(process.StandardError, 0, toolStop.Token);
        var drains = Task.WhenAll(stdout, stderr);
        try
        {
            toolStop.Token.ThrowIfCancellationRequested();
            started?.Invoke(process);
            await process.WaitForExitAsync(toolStop.Token).ConfigureAwait(false);
            var outputs = await drains.WaitAsync(toolStop.Token).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            return new(process.ExitCode, outputs[0].Text, outputs[0].Truncated);
        }
        finally
        {
            if (!drains.IsCompletedSuccessfully)
            {
                // Pipe reads can finish after a cancellation or launch-observer failure.
                _ = drains.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private static async Task<(string Text, bool Truncated)> DrainAsync(StreamReader reader, int limit, CancellationToken stop)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), stop).ConfigureAwait(false)) != 0)
        {
            var retained = Math.Min(read, limit - text.Length);
            text.Append(buffer, 0, retained);
            truncated |= retained < read;
        }
        return (text.ToString(), truncated);
    }
}
