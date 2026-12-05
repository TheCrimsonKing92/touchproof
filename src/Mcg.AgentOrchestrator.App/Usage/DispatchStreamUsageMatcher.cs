using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Usage;

internal abstract record StreamUsageMatch
{
    internal sealed record Matched(string StreamPath, ProviderReportedUsage Usage) : StreamUsageMatch;
    internal sealed record Unmatched(string Reason, string? StreamPath = null) : StreamUsageMatch;
}

internal sealed class DispatchStreamUsageMatcher(string logDirectory)
{
    private const string LaunchSuffix = ".dispatch.json";
    private const string StdoutSuffix = ".out.log";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Lazy<LaunchIndex> _launches = new(() => ReadIndex(logDirectory));

    internal StreamUsageMatch Match(DispatchUsageAttempt attempt)
    {
        var identity = new AttemptIdentity(new TaskId(attempt.Identity.TaskId), attempt.Dispatch.DispatchedAt);
        var index = _launches.Value;
        var candidates = index.ByAttempt[identity].ToList();

        // A persisted process path can locate an attempt outside the configured log directory.
        if (attempt.Process is { } process &&
            NormalizePath(process.StandardOutputPath, process.WorkingDirectory) is { } stdout &&
            stdout.EndsWith(StdoutSuffix, PathComparison))
        {
            var launchPath = stdout[..^StdoutSuffix.Length] + LaunchSuffix;
            var explicitCandidate = index.ByPath.GetValueOrDefault(launchPath) ?? ReadLaunch(launchPath);
            if (IdentityMismatch(explicitCandidate, identity) is { } reason)
                return new StreamUsageMatch.Unmatched(reason, stdout);
            candidates.Add(explicitCandidate);
        }

        if (candidates.Count == 0)
            return new StreamUsageMatch.Unmatched("no-launch-parameters");

        if (candidates.Any(candidate => !PathComparer.Equals(candidate.StoredStdoutPath, candidate.StdoutPath)))
            return new StreamUsageMatch.Unmatched("stdout-path-mismatch");
        var streams = candidates.Select(candidate => candidate.StdoutPath).Distinct(PathComparer).ToArray();
        if (streams.Length > 1)
            return new StreamUsageMatch.Unmatched("multiple-streams");
        return MatchStream(streams[0]);
    }

    private static string? IdentityMismatch(LaunchCandidate candidate, AttemptIdentity identity)
    {
        if (candidate.ReadFailure is { } failure)
            return failure;
        if (candidate.Task != identity.Task)
            return "task-mismatch";
        return candidate.Time != identity.Time ? "attempt-time-mismatch" : null;
    }

    private static LaunchIndex ReadIndex(string directory)
    {
        var byPath = Directory.EnumerateFiles(Path.GetFullPath(directory), "*" + LaunchSuffix)
            .ToDictionary(path => path, ReadLaunch, PathComparer);
        var byAttempt = byPath.Values
            .Where(candidate => candidate.Task is not null && candidate.Time.HasValue && candidate.ReadFailure is null)
            .ToLookup(candidate => new AttemptIdentity(candidate.Task!, candidate.Time!.Value));
        return new(byPath, byAttempt);
    }

    private static LaunchCandidate ReadLaunch(string path)
    {
        var stdout = path[..^LaunchSuffix.Length] + StdoutSuffix;
        try
        {
            var launch = DispatchProcessHost.ReadParameters(path);
            if (launch.Kind != DispatchProcessHost.WorkerDispatchKind)
                return new(stdout, ReadFailure: "not-worker-launch");
            return new(stdout, NormalizePath(launch.StdoutPath, launch.WorkingDirectory),
                launch.WorkerTaskId is { } taskId ? new TaskId(taskId) : null, launch.DispatchAttemptAt);
        }
        catch (FileNotFoundException)
        {
            return new(stdout, ReadFailure: "no-launch-parameters");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new(stdout, ReadFailure: "launch-parameters-unreadable");
        }
    }

    private static string? NormalizePath(string? path, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, Path.GetFullPath(workingDirectory ?? "."));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static StreamUsageMatch MatchStream(string stdout)
    {
        // Codex normalization preserves the raw stream in this sibling before rewriting stdout.
        var path = stdout + ".jsonl";
        try
        {
            StreamReader reader;
            try
            {
                reader = OpenStream(path);
            }
            catch (FileNotFoundException)
            {
                path = stdout;
                reader = OpenStream(path);
            }

            using (reader)
                return ReadTerminalUsage(reader, path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StreamUsageMatch.Unmatched("missing-stream", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StreamUsageMatch.Unmatched("stream-unreadable", path);
        }
    }

    private static StreamReader OpenStream(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    private static StreamUsageMatch ReadTerminalUsage(StreamReader reader, string path)
    {
        string? terminal = null;
        while (reader.ReadLine() is { } line)
        {
            if (!HasTerminalUsage(line))
                continue;
            if (terminal is not null)
                return new StreamUsageMatch.Unmatched("multiple-terminal-usage", path);
            terminal = line;
        }

        if (terminal is null)
            return new StreamUsageMatch.Unmatched("no-terminal-usage", path);
        var parsed = CodexJsonlUsageParser.Parse(terminal);
        if (parsed.UsageUnavailableReason == "malformed")
            return new StreamUsageMatch.Unmatched("malformed-usage", path);
        return parsed.Usage is { } usage
            ? new StreamUsageMatch.Matched(path, usage)
            : new StreamUsageMatch.Unmatched("usage-" + parsed.UsageUnavailableReason, path);
    }

    private static bool HasTerminalUsage(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("turn.completed") && root.TryGetProperty("usage", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private readonly record struct AttemptIdentity(TaskId Task, DateTimeOffset Time);
    private sealed record LaunchCandidate(string StdoutPath, string? StoredStdoutPath = null,
        TaskId? Task = null, DateTimeOffset? Time = null, string? ReadFailure = null);
    private sealed record LaunchIndex(
        IReadOnlyDictionary<string, LaunchCandidate> ByPath,
        ILookup<AttemptIdentity, LaunchCandidate> ByAttempt);
}
