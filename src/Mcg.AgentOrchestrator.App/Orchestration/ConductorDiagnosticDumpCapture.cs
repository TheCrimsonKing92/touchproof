using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal interface IConductorDiagnosticDumpCapture
{
    Task<ConductorDumpCaptureResult> CaptureAsync(
        int? processId, string outputDirectory, CancellationToken cancellationToken);
}

internal sealed record ConductorDumpCaptureResult(bool Captured, string? DumpPath, string Reason)
{
    internal static ConductorDumpCaptureResult NotCaptured(string reason) => new(false, null, reason);

    internal string FormatEventField() => Captured
        ? $"dump=captured path={DumpPath}"
        : $"dump=not-captured reason={Reason}";
}

internal sealed class DotnetDumpConductorDiagnosticDumpCapture(
    Func<string?>? resolveTool = null,
    Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<int>>? runProcess = null,
    TimeSpan? timeout = null) : IConductorDiagnosticDumpCapture
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(2);

    public async Task<ConductorDumpCaptureResult> CaptureAsync(
        int? processId, string outputDirectory, CancellationToken cancellationToken)
    {
        if (processId is not > 0) return ConductorDumpCaptureResult.NotCaptured("pid-unknown");
        var tool = resolveTool is null ? DotnetDiagnosticTool.ResolveDump() : resolveTool();
        if (string.IsNullOrWhiteSpace(tool)) return ConductorDumpCaptureResult.NotCaptured("tool-missing");

        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory,
            $"conductor-tick-stall-{processId}-{DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)}.dmp");
        var args = DotnetDiagnosticTool.HeapCollectArguments(processId.Value, path);
        try
        {
            var exitCode = await (runProcess ?? RunProcessAsync)(tool, args, _timeout, cancellationToken)
                .ConfigureAwait(false);
            return exitCode == 0 && File.Exists(path)
                ? new ConductorDumpCaptureResult(true, path, "captured")
                : ConductorDumpCaptureResult.NotCaptured(exitCode == 0 ? "output-missing" : $"exit={exitCode}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ConductorDumpCaptureResult.NotCaptured("timeout");
        }
        catch (Exception ex)
        {
            return ConductorDumpCaptureResult.NotCaptured($"error={ex.GetType().Name}");
        }
    }

    private static async Task<int> RunProcessAsync(
        string tool, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        return (await DotnetDiagnosticTool.RunAsync(tool, args, timeoutCts.Token).ConfigureAwait(false)).ExitCode;
    }
}
