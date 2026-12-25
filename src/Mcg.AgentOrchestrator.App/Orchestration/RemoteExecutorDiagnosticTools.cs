using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum ExecutorDiagnosticToolStatus { Matching, Installed, Updated, Failed, Deferred, Unverified }

internal sealed record ExecutorDiagnosticToolResult(
    ExecutorDiagnosticToolPin Pin, ExecutorDiagnosticToolStatus Status, string? Reason = null, DateTimeOffset? FailedAt = null);

internal sealed record ExecutorDiagnosticToolsReport(
    string? ListFailure, IReadOnlyList<ExecutorDiagnosticToolResult> Results)
{
    internal DiagnosticListEvidence? ListEvidence { get; init; }
    internal long? RecoveredElapsedMs { get; init; }
}

internal sealed record DiagnosticListEvidence(long ElapsedMs, bool Started, int? ExitCode, string Stderr)
{
    internal string Format() =>
        $"elapsed_ms={ElapsedMs} started={(Started ? "true" : "false")} exit={ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"} stderr={JsonSerializer.Serialize(Stderr)}";
}

internal sealed class RemoteExecutorDiagnosticTools(
    Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> transport,
    TimeSpan listBound, TimeSpan installBound, TimeProvider clock)
{
    private const string DotnetUnavailable = "diagnostic-dotnet-unavailable";

    internal ExecutorDiagnosticToolsReport Reconcile(RemoteLaneExecutorEntry entry, string workingDirectory,
        Func<ExecutorDiagnosticToolPin, bool> installSuppressed, CancellationToken stop = default)
    {
        const string listCommand = "dotnet tool list --global";
        var (list, listFailure, elapsedMs) = RunCommand(listCommand, listBound);
        var retried = listFailure == "timed-out";
        if (retried)
            (list, listFailure, elapsedMs) = RunCommand(listCommand, installBound);

        if (listFailure is not null)
        {
            // Only a positive prerequisite signal is attributed to the first pin.
            var unverified = Unverified(listFailure);
            if (listFailure != DotnetUnavailable)
            {
                var stderr = list?.Stderr?.Split(['\r', '\n']).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
                return unverified with { ListEvidence = new(elapsedMs, list?.ChildProcessId is not null, list?.ExitCode, stderr) };
            }

            var unverifiedResults = unverified.Results.ToArray();
            var first = unverifiedResults[0].Pin;
            unverifiedResults[0] = installSuppressed(first)
                ? new(first, ExecutorDiagnosticToolStatus.Deferred)
                : Failed(first, listFailure);
            return new(null, unverifiedResults);
        }

        if (list!.CaptureLimited || !TryReadInventory(list.Output, out var inventory))
            return Unverified("inventory-unparsable");

        var results = new List<ExecutorDiagnosticToolResult>(ExecutorDiagnosticToolPins.All.Length);
        foreach (var pin in ExecutorDiagnosticToolPins.All)
        {
            stop.ThrowIfCancellationRequested();
            var present = inventory.TryGetValue(pin.PackageId, out var version);
            if (version == pin.Version)
            {
                results.Add(new(pin, ExecutorDiagnosticToolStatus.Matching));
                continue;
            }
            if (installSuppressed(pin))
            {
                results.Add(new(pin, ExecutorDiagnosticToolStatus.Deferred));
                continue;
            }

            if (!IsSafeArgument(pin.PackageId) || !IsSafeArgument(pin.Version))
                throw new InvalidOperationException("Diagnostic tool pins must be safe PowerShell arguments.");

            var operation = present ? "update" : "install";
            var downgrade = present ? " --allow-downgrade" : "";
            var (_, failure, _) = RunCommand($"dotnet tool {operation} --global {pin.PackageId} --version {pin.Version}{downgrade}", installBound);
            var status = present ? ExecutorDiagnosticToolStatus.Updated : ExecutorDiagnosticToolStatus.Installed;
            results.Add(failure is null ? new(pin, status) : Failed(pin, failure));
        }
        return new(null, results) { RecoveredElapsedMs = retried ? elapsedMs : null };

        ExecutorDiagnosticToolResult Failed(ExecutorDiagnosticToolPin pin, string reason) =>
            new(pin, ExecutorDiagnosticToolStatus.Failed, reason, clock.GetUtcNow());

        (GoalAcceptanceVerifier.CommandResult? Result, string? Failure, long ElapsedMs) RunCommand(string command, TimeSpan bound)
        {
            stop.ThrowIfCancellationRequested();
            var script = $"try {{ {command}; exit $LASTEXITCODE }} " +
                $"catch [System.Management.Automation.CommandNotFoundException] {{ Write-Output {DotnetUnavailable}; exit 1 }}";
            GoalAcceptanceVerifier.CommandResult result;
            var start = clock.GetTimestamp();
            try
            {
                result = transport([SshRemoteLaneExecutor.SshPath, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", entry.AdminAlias!,
                    "powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
                    workingDirectory, bound, stop).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                return (null, ex is TimeoutException ? "timed-out" : "transport-error", (long)clock.GetElapsedTime(start).TotalMilliseconds);
            }

            stop.ThrowIfCancellationRequested();
            var elapsed = (long)(result.Elapsed ?? clock.GetElapsedTime(start)).TotalMilliseconds;
            if (result.TimedOut) return (result, "timed-out", elapsed);
            if (result.ExitCode == 0) return (result, null, elapsed);
            if ((result.ExitCode == 1 && result.Output.Trim() == DotnetUnavailable) ||
                (result.Stderr?.Split('\n').Any(line => line.Trim() == "No .NET SDKs were found.") ?? false))
                return (result, DotnetUnavailable, elapsed);
            return (result, "remote-exit-" + result.ExitCode.ToString(CultureInfo.InvariantCulture), elapsed);
        }
    }

    private static ExecutorDiagnosticToolsReport Unverified(string reason) => new(reason,
        ExecutorDiagnosticToolPins.All.Select(pin => new ExecutorDiagnosticToolResult(pin, ExecutorDiagnosticToolStatus.Unverified, reason)).ToArray());

    private static bool TryReadInventory(string output, out Dictionary<string, string> inventory)
    {
        inventory = new(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } line)
        {
            var header = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (header is not ["Package", "Id", "Version", "Commands"]) continue;

            var separator = lines.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(separator) || separator.Any(c => c != '-')) return false;

            while (lines.ReadLine() is { } row)
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0) continue;
                if (fields.Length < 3 || !IsPackageVersion(fields[1]) || !inventory.TryAdd(fields[0], fields[1]))
                    return false;
            }
            return true;
        }
        return false;
    }

    private static bool IsPackageVersion(string value)
    {
        var suffix = value.IndexOfAny(['-', '+']);
        return Version.TryParse(suffix < 0 ? value.AsSpan() : value.AsSpan(0, suffix), out _);
    }

    private static bool IsSafeArgument(string value) => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
}
