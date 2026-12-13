using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record WorkerProcessRunRequest(
    string Command,
    string WorkingDirectory,
    TimeSpan? Timeout = null,
    string? StandardInput = null,
    ProcessOutputDrainPolicy? OutputDrainPolicy = null,
    bool RequireOwnedProcessGroup = false);

public sealed record WorkerProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    bool CaptureLimited = false);

public sealed record WorkerProcessDirectRunRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    TimeSpan? Timeout = null,
    string? StandardInput = null,
    ProcessOutputDrainPolicy? OutputDrainPolicy = null,
    bool RequireOwnedProcessGroup = false,
    bool CreateNoWindow = true,
    bool RequireWindowlessConsole = false)
{
    public string[] ToArgumentVector() => [FileName, .. Arguments];
}

public static partial class WorkerProcessRunner
{
    public static ProcessStartInfo BuildPowerShellStartInfo(
        string command,
        string workingDirectory,
        bool redirectStandardInput = true)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = WorkerShell.Executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        if (redirectStandardInput)
        {
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        foreach (var argument in WorkerShell.BaseArguments())
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(command);
        HarnessHookRootContract.Apply(startInfo);
        return startInfo;
    }

    public static ProcessStartInfo BuildDirectStartInfo(
        string fileName, IReadOnlyList<string> arguments, string workingDirectory,
        bool redirectStandardInput = true, bool createNoWindow = true)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = createNoWindow,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (redirectStandardInput)
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        HarnessHookRootContract.Apply(startInfo);
        return startInfo;
    }

    public static Task<WorkerProcessRunResult> RunBufferedAsync(
        WorkerProcessRunRequest request,
        CancellationToken cancellationToken)
        => RunBufferedCoreAsync(BuildPowerShellStartInfo(request.Command, request.WorkingDirectory),
            request.Timeout, request.StandardInput, request.OutputDrainPolicy, request.RequireOwnedProcessGroup, cancellationToken);

    public static Task<WorkerProcessRunResult> RunBufferedDirectAsync(
        WorkerProcessDirectRunRequest request, CancellationToken cancellationToken)
        => RunBufferedCoreAsync(BuildDirectStartInfo(request.FileName, request.Arguments, request.WorkingDirectory,
                createNoWindow: request.CreateNoWindow || request.RequireWindowlessConsole),
            request.Timeout, request.StandardInput, request.OutputDrainPolicy, request.RequireOwnedProcessGroup, cancellationToken);

    private static async Task<WorkerProcessRunResult> RunBufferedCoreAsync(
        ProcessStartInfo startInfo, TimeSpan? timeout, string? standardInput,
        ProcessOutputDrainPolicy? outputDrainPolicy, bool requireOwnedProcessGroup,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = timeout is { } duration
            ? new CancellationTokenSource(duration)
            : new CancellationTokenSource();
        using var linkedCts = timeout is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var process = HandleListProcessLauncher.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start worker process.");
        OwnedProcessGroup? processGroup = null;
        try
        {
            processGroup = OwnedProcessGroup.Attach(process);
        }
        catch
        {
            if (requireOwnedProcessGroup)
            {
                TryKillProcessTree(process, null);
                throw;
            }
            // Process groups are a cleanup backstop. If assignment is unavailable, keep the
            // command path alive and fall back to direct tree-kill on cancellation.
        }

        try
        {
            if (standardInput is null)
            {
                try { process.StandardInput.Close(); } catch { }
            }
            else
            {
                try
                {
                    await process.StandardInput.WriteAsync(standardInput).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch
                {
                    try { process.StandardInput.Close(); } catch { }
                    throw;
                }
            }

            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdout, drainCts.Token);
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderr, drainCts.Token);

            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);

            var drainPolicy = (outputDrainPolicy ?? ProcessOutputDrainPolicy.Default).Validate();
            await DrainOutputAsync(process, processGroup, drainCts, stdoutTask, stderrTask, drainPolicy).ConfigureAwait(false);

            return new WorkerProcessRunResult(
                process.ExitCode,
                Encoding.UTF8.GetString(stdout.ToArray()),
                Encoding.UTF8.GetString(stderr.ToArray()));
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process, processGroup);
            throw;
        }
        finally
        {
            WorkerProcessJobs.ReadAccountingAndDispose(processGroup, kill: false, captureAccounting: false, out _);
        }
    }

    public static async IAsyncEnumerable<string> RunStreamingAsync(
        WorkerProcessRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var startInfo = BuildPowerShellStartInfo(request.Command, request.WorkingDirectory);
        using var process = HandleListProcessLauncher.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start worker process.");

        try { process.StandardInput.Close(); } catch { }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            yield return line;
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process, null);
            throw;
        }
    }

    private static async Task DrainOutputAsync(
        HandleListLaunchedProcess process,
        OwnedProcessGroup? processGroup,
        CancellationTokenSource drainCts,
        Task stdoutTask,
        Task stderrTask,
        ProcessOutputDrainPolicy drainPolicy)
    {
        var drainTask = Task.WhenAll(stdoutTask, stderrTask);
        if (await Task.WhenAny(drainTask, Task.Delay(drainPolicy.Completion)).ConfigureAwait(false) == drainTask)
        {
            await drainTask.ConfigureAwait(false);
            return;
        }

        drainCts.Cancel();
        TryKillProcessTree(process, processGroup);
        try { await Task.WhenAny(drainTask, Task.Delay(drainPolicy.CancellationGrace)).ConfigureAwait(false); } catch { }
    }

    private static void TryKillProcessTree(HandleListLaunchedProcess process, OwnedProcessGroup? processGroup)
    {
        try { WorkerProcessJobs.ReadAccountingAndDispose(processGroup, kill: true, captureAccounting: false, out _); } catch { }
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch { }
        try { process.WaitForExit(5000); } catch { }
    }
}
