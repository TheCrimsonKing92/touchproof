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

    internal ShadowStartBaseline? Baseline { get; init; }
    internal Func<ulong?>? ReadBusyMillicores { get; init; }

    internal static Task<AcceptanceCheckResult?> RunIfTriggeredAsync(IReadOnlyList<string>? paths, string? home,
        string worktree, DotnetTestBuildPhase? phase, IReadOnlyList<AcceptanceCheckResult> checks,
        TimeSpan timeout, CancellationToken token) =>
        new ShadowStartGateStep().RunAsync(paths, home, worktree, phase, checks, timeout, token);

    internal async Task<AcceptanceCheckResult?> RunAsync(IReadOnlyList<string>? paths, string? home,
        string worktree, DotnetTestBuildPhase? phase, IReadOnlyList<AcceptanceCheckResult> checks,
        TimeSpan timeout, CancellationToken token)
    {
        if (!ShadowStartPathTrigger.Touches(paths ?? [])) return null;
        ShadowStartBaseline.Snapshot? snapshot = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var baseline = Baseline ?? ShadowStartBaseline.ForWorktree(worktree);
            snapshot = baseline.ReadSnapshot();
            var limits = snapshot?.LaunchLimits();
            if (phase?.Run is { } build && !build.Result.Passed) return Apparatus(snapshot, "candidate-artifact");
            var artifacts = phase?.BuildEnvironment?.ArtifactsPath ?? checks.LastOrDefault(c => c.Passed && c.ArtifactsPath is not null)?.ArtifactsPath;
            if (string.IsNullOrWhiteSpace(artifacts)) return Apparatus(snapshot, "candidate-artifact");
            var outputs = VstestOutputCompletenessProbe.ResolveOutputDirectories(
                artifacts, App + ".csproj", phase?.BuildArguments ?? []);
            if (outputs.Count != 1) return Apparatus(snapshot, "candidate-artifact");
            var directory = outputs[0];

            var dll = Path.GetFullPath(Path.Combine(directory, App + ".dll"));
            var candidate = Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null);
            if (!File.Exists(dll) || !File.Exists(candidate)) return Apparatus(snapshot, "candidate-artifact");

            var source = Path.GetFullPath(home ?? HostLedgerStateDirectory.Resolve(worktree));
            var scratch = Path.GetFullPath(Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("shadow-start-gate"),
                Guid.NewGuid().ToString("N")));
            if (Overlaps(source, scratch) || Overlaps(Path.GetFullPath(worktree), scratch) || Path.Exists(scratch))
                return Apparatus(snapshot, "scratch-containment");

            var host = OperatingSystem.IsWindows()
                ? AcceptanceBareCommandResolver.Resolve("dotnet", new ProcessStartInfo().Environment, worktree, ".exe")
                : "dotnet";
            if (host is null) return Apparatus(snapshot, "dotnet-unavailable");
            List<string> arguments = [dll, "shadow-start", "--source", source, "--scratch", scratch,
                "--scratch-retention", "disposable", "--candidate", candidate];
            if (limits is not null)
            {
                arguments.AddRange(["--startup-ceiling-seconds", Seconds(limits.StartupMs),
                    "--budget-seconds", Seconds(limits.TotalMs)]);
                timeout = TimeSpan.FromTicks(limits.TotalMs * TimeSpan.TicksPerMillisecond);
            }
            var request = new WorkerProcessDirectRunRequest(host, arguments, Path.GetFullPath(worktree), timeout,
                RequireOwnedProcessGroup: true);
            using var capture = LaunchLockTelemetry.BeginCapture();
            var clock = TimeProvider.System;
            using var observation = ReadBusyMillicores is null
                ? GateHostSampler.Current?.BeginObservation(CheckName, capture, clock.GetTimestamp()) : null;
            var result = await Launch(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var busy = ReadBusyMillicores is null ? Measure(observation, clock) : ReadBusyMillicores();
            return await JudgeAsync(result, baseline, snapshot, limits, busy, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Apparatus(snapshot, "timeout"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Apparatus(snapshot, ex.Message);
        }
    }

    private static string Seconds(long milliseconds) =>
        (milliseconds / 1000m).ToString(CultureInfo.InvariantCulture);

    private static ulong? Measure(GateHostSampler.Observation? observation, TimeProvider clock)
    {
        if (observation is null || !OperatingSystem.IsWindows()) return null;
        var reading = new GateHostSampler.WindowsNativeReader(clock).ReadHost();
        var row = observation.TakeSample(clock, reading, clock.GetTimestamp(), clock.GetUtcNow(),
            AcceptanceGatePhaseNames.ShadowObservation, false);
        return row.Flags.HasFlag(GateHostSampleFlags.CpuUnavailable) ? null : row.BusyMillicores;
    }

    private static async Task<WorkerProcessRunResult> LaunchOwnedAsync(WorkerProcessDirectRunRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (request.Timeout is { } timeout && timeout.TotalMilliseconds <= uint.MaxValue - 1)
            deadline.CancelAfter(timeout);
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

    private static AcceptanceCheckResult Apparatus(ShadowStartBaseline.Snapshot? snapshot, string detail, bool recorded = false)
    {
        var control = snapshot is null ? "baseline=missing" : $"baseline_max_first_tick_ms={snapshot.MaximumFirstTickMs}";
        var summary = $"{control} attribution=apparatus recorded={(recorded ? "true" : "false")} {detail}";
        return new(CheckName, false, null, summary, ResultSummary: summary,
            FailureClassification: "shadow-start-baseline-apparatus");
    }

    private static async Task<AcceptanceCheckResult> JudgeAsync(WorkerProcessRunResult result,
        ShadowStartBaseline baseline, ShadowStartBaseline.Snapshot? snapshot, ShadowStartBaseline.Limits? limits,
        ulong? busy, CancellationToken token)
    {
        var output = result.StandardOutput + "\n" + result.StandardError;
        var reports = output.Split(new[] { '\r', '\n' })
            .Where(line => line.StartsWith("SHADOW_START result=", StringComparison.Ordinal)).ToArray();
        if (result.TimedOut || result.CaptureLimited || reports.Length != 1)
            return Apparatus(snapshot, result.TimedOut ? "timeout" : "invalid-report");

        var match = Regex.Match(reports[0],
            @"^SHADOW_START result=(pass|fail) assertion=(\S+) wall_ms=([0-9]+|unavailable) peak_working_set_bytes=([0-9]+|unavailable) first_tick_ms=([0-9]+|unavailable)(?: |$)");
        if (!match.Success) return Apparatus(snapshot, "invalid-report");
        var assertion = match.Groups[2].Value;
        var wall = Metric(match.Groups[3].Value);
        var peak = Metric(match.Groups[4].Value);
        var tick = Metric(match.Groups[5].Value);
        var passed = match.Groups[1].Value == "pass";
        var summary = $"assertion={assertion} wall_ms={match.Groups[3].Value} peak_working_set_bytes={match.Groups[4].Value}" +
            $" first_tick_ms={match.Groups[5].Value} busy_millicores={busy?.ToString() ?? "unavailable"}";
        if (passed && result.ExitCode is not (0 or 2)) return Apparatus(snapshot, $"unexpected-exit={result.ExitCode}");
        if (passed != (assertion == "none") || (passed && (wall is null || peak is null || tick is null)))
            return Apparatus(snapshot, "invalid-report");

        if (snapshot is not null)
        {
            var maximum = snapshot.MaximumFirstTickMs;
            summary += $" baseline_max_first_tick_ms={maximum}";
            if (assertion == "startup-ceiling" || (tick is long measured && !snapshot.Accepts(measured)))
            {
                summary += $" startup_allowance_ms={limits!.StartupMs}";
                summary += tick is long value
                    ? $" delta_ms={value - maximum:+0;-0;0}"
                    : $" delta_ms=unavailable delta_ms_lower_bound=+{limits.StartupMs - maximum}";
                passed = false;
            }
            if (!passed)
                return new(CheckName, false, result.ExitCode, output, DurationMilliseconds: wall, ResultSummary: summary);
        }
        if (!passed || busy is null) return Apparatus(snapshot, summary);
        try
        {
            await baseline.RecordAsync(new(tick!.Value, wall!.Value, peak!.Value, busy.Value), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Apparatus(snapshot, $"{summary} storage={ex.Message}");
        }
        return snapshot is null ? Apparatus(null, summary, recorded: true)
            : new(CheckName, true, result.ExitCode, output, DurationMilliseconds: wall, ResultSummary: summary);
    }

    private static long? Metric(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
