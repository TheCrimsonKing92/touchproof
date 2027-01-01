using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class ShadowStartGateStep
{
    private const string CheckName = "live-state shadow start";
    private const string App = "Mcg.AgentOrchestrator.App";
    // The command holds a host-wide exclusive run.lock.
    private static readonly SemaphoreSlim Slot = new(1, 1);

    internal Func<WorkerProcessDirectRunRequest, CancellationToken, Task<WorkerProcessRunResult>> Launch { get; init; } =
        LaunchOwnedAsync;
    internal string? CandidateDirectoryForTests { get; init; }

    internal sealed class Run : IAsyncDisposable
    {
        internal readonly TaskCompletionSource<string?> LanesFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Stop;
        internal readonly Task<AcceptanceCheckResult> Check;

        internal Run(CancellationToken token, Func<Run, Task<AcceptanceCheckResult>> start)
        {
            Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Check = start(this);
        }

        public async ValueTask DisposeAsync()
        {
            using (Stop)
            {
                if (!Check.IsCompleted) await Stop.CancelAsync().ConfigureAwait(false);
                try { await Check.ConfigureAwait(false); }
                catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
            }
        }
    }

    internal Run? Start(IReadOnlyList<string>? paths, string? home, string worktree, DotnetTestBuildPhase? phase,
        TimeSpan timeout, CancellationToken token) =>
        ShadowStartPathTrigger.Touches(paths ?? [])
            ? new Run(token, run => ExecuteAsync(run, home, worktree, phase, timeout))
            : null;

    private async Task<AcceptanceCheckResult> ExecuteAsync(Run run, string? home, string worktree,
        DotnetTestBuildPhase? phase, TimeSpan timeout)
    {
        var token = run.Stop.Token;
        try
        {
            var directory = CandidateDirectoryForTests;
            if (directory is null)
            {
                // A cached or skipped lane may never signal the shared build.
                if (phase is not null)
                    await Task.WhenAny(phase.BuildCompleted.Task, run.LanesFinished.Task).WaitAsync(token).ConfigureAwait(false);
                if (phase?.Run is { } build && !build.Result.Passed) return Failure("candidate-artifact");
                var artifacts = phase?.BuildEnvironment?.ArtifactsPath ?? await run.LanesFinished.Task.WaitAsync(token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(artifacts)) return Failure("candidate-artifact");
                var outputs = VstestOutputCompletenessProbe.ResolveOutputDirectories(
                    artifacts, App + ".csproj", phase?.BuildArguments ?? []);
                if (outputs.Count != 1) return Failure("candidate-artifact");
                directory = outputs[0];
            }

            var dll = Path.GetFullPath(Path.Combine(directory, App + ".dll"));
            var candidate = Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null);
            if (!File.Exists(dll) || !File.Exists(candidate)) return Failure("candidate-artifact");

            var source = Path.GetFullPath(home ?? HostLedgerStateDirectory.Resolve(worktree));
            var scratch = Path.GetFullPath(Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("shadow-start-gate"),
                Guid.NewGuid().ToString("N")));
            if (Overlaps(source, scratch) || Overlaps(Path.GetFullPath(worktree), scratch) || Path.Exists(scratch))
                return Failure("scratch-containment");

            var host = OperatingSystem.IsWindows()
                ? AcceptanceBareCommandResolver.Resolve("dotnet", new ProcessStartInfo().Environment, worktree, ".exe")
                : "dotnet";
            if (host is null) return Failure("dotnet-unavailable");
            var request = new WorkerProcessDirectRunRequest(host,
                [dll, "shadow-start", "--source", source, "--scratch", scratch,
                    "--scratch-retention", "disposable", "--candidate", candidate],
                Path.GetFullPath(worktree), timeout, RequireOwnedProcessGroup: true);

            return Parse(await Launch(request, token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failure("timeout"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure("launch", ex.Message);
        }
    }

    private static async Task<WorkerProcessRunResult> LaunchOwnedAsync(WorkerProcessDirectRunRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(request.Timeout!.Value);
        await Slot.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            return await WorkerProcessRunner.RunBoundedDirectAsync(request, 64 * 1024, deadline.Token).ConfigureAwait(false);
        }
        finally { Slot.Release(); }
    }

    private static bool Overlaps(string left, string right) =>
        Path.TrimEndingDirectorySeparator(left).Equals(Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(Path.TrimEndingDirectorySeparator(right) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(Path.TrimEndingDirectorySeparator(left) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static AcceptanceCheckResult Failure(string assertion, string? detail = null) =>
        new(CheckName, false, 1, $"assertion={assertion} {detail}", ResultSummary: $"assertion={assertion}");

    private static AcceptanceCheckResult Parse(WorkerProcessRunResult result)
    {
        var output = result.StandardOutput + "\n" + result.StandardError;
        var reports = output.Split(new[] { '\r', '\n' }).Where(line => line.StartsWith("SHADOW_START result=", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (reports.Length != 1) return Failure(result.TimedOut ? "timeout" : "invalid-report", output);
        var line = reports[0];
        var match = Regex.Match(line,
            @"^SHADOW_START result=(pass|fail) assertion=(\S+) wall_ms=(\d+|unavailable) peak_working_set_bytes=(\d+|unavailable) first_tick_ms=(\d+|unavailable)(?: |$)");
        if (!match.Success) return Failure("invalid-report", output);
        var assertion = match.Groups[2].Value;
        var wall = Metric(match.Groups[3].Value);
        var peak = Metric(match.Groups[4].Value);
        var passed = result is { ExitCode: 0, TimedOut: false, CaptureLimited: false } &&
            match.Groups[1].Value == "pass" && assertion == "none" && wall.HasValue && peak.HasValue &&
            Metric(match.Groups[5].Value).HasValue;
        var summary = $"assertion={assertion} wall_ms={Format(wall)} peak_working_set_bytes={Format(peak)} exit={result.ExitCode}";
        if (result.ExitCode == 2) summary += " cleanup=deferred";
        if (result.TimedOut) summary += " timeout";
        if (result.CaptureLimited) summary += " capture-limited";
        return new(CheckName, passed, result.ExitCode, output, DurationMilliseconds: wall, ResultSummary: summary);

        static long? Metric(string value) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        static string Format(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unavailable";
    }
}

internal static class ShadowStartGateCompletion
{
    internal static async Task<AcceptanceCheckResult?> CompleteAsync(this ShadowStartGateStep.Run? run,
        IReadOnlyList<AcceptanceCheckResult> checks)
    {
        if (run is null) return null;
        run.LanesFinished.SetResult(checks.LastOrDefault(check => check.Passed && check.ArtifactsPath is not null)?.ArtifactsPath);
        return await run.Check.ConfigureAwait(false);
    }
}
