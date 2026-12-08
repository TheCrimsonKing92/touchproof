using System.Diagnostics;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class DeveloperCompletionStructuralPreflightMemo
{
    private const int GitInspectionBudgetMilliseconds = 2000;
    private readonly Dictionary<GoalId, Entry> _entries = new();

    internal DeveloperCompletionStructuralFindings Run(GoalId goal, string worktreePath, string integrationBranch,
        string? projectHomeDirectory, Func<DeveloperCompletionStructuralFindings> evaluate, TimeSpan bound)
    {
        using var timing = ConductorTickStepLedger.OpenWalkSubstep("candidate-structural-preflight");
        var key = ReadInputs(worktreePath, integrationBranch, projectHomeDirectory);
        if (key is null)
        {
            lock (_entries) _entries.Remove(goal);
            ConductorTickStepLedger.CountWalkCandidateMemo(hit: false);
            return BoundedStructuralPreflight.Run(evaluate, bound);
        }

        Entry entry;
        bool hit;
        lock (_entries)
        {
            hit = _entries.TryGetValue(goal, out var current) && current.Key == key &&
                (!current.Work.IsCompleted || current.Work.IsCompletedSuccessfully && !current.TimedOut);
            if (hit)
            {
                entry = current!;
            }
            else
            {
                foreach (var removed in _entries.Where(pair => !Directory.Exists(pair.Value.Key.WorktreePath)).ToArray())
                    _entries.Remove(removed.Key);
                _entries[goal] = entry = new(key, Task.Run(evaluate),
                    new(() => ReadInputs(worktreePath, integrationBranch, projectHomeDirectory) == key));
            }
        }
        ConductorTickStepLedger.CountWalkCandidateMemo(hit);

        try
        {
            var findings = BoundedStructuralPreflight.Await(entry.Work, bound);
            if (!findings.EvaluationComplete || !entry.InputsStillMatch.Value)
                Remove(goal, entry);
            return findings;
        }
        catch (TimeoutException) when (!entry.Work.IsFaulted)
        {
            // Keep sharing a running scan, but retry once the abandoned scan finishes.
            lock (_entries) entry.TimedOut = true;
            throw;
        }
        catch
        {
            Remove(goal, entry);
            throw;
        }
    }

    private void Remove(GoalId goal, Entry entry)
    {
        lock (_entries)
        {
            if (_entries.GetValueOrDefault(goal) == entry)
                _entries.Remove(goal);
        }
    }

    private static InputKey? ReadInputs(string worktreePath, string integrationBranch, string? projectHomeDirectory)
    {
        try
        {
            worktreePath = Path.GetFullPath(worktreePath);
            var mainRef = $"refs/heads/{integrationBranch}";
            if (!GitRefFileResolver.TryResolve(worktreePath, "HEAD", out var head) ||
                !GitRefFileResolver.TryResolve(worktreePath, mainRef, out var main))
                return null;

            // A slow inspection must fall back to the usual bounded preflight.
            var inspection = Stopwatch.StartNew();
            GitCli.GitResult Inspect(params string[] arguments)
            {
                var remaining = GitInspectionBudgetMilliseconds - inspection.ElapsedMilliseconds;
                return remaining > 0 ? GitCli.RunWithRawUtf8Output(worktreePath, (int)remaining, arguments) : default;
            }

            var status = Inspect("-c", "core.fsmonitor=false", "status",
                "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none");
            if (!Succeeded(status) || status.Output.Length != 0)
                return null;

            // Status can omit assume-unchanged or skip-worktree inputs. Links can read outside the revision.
            var index = Inspect("ls-files", "--stage", "-v", "-z");
            if (!Succeeded(index) || index.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(entry =>
                    !entry.StartsWith("H 100644 ", StringComparison.Ordinal) && !entry.StartsWith("H 100755 ", StringComparison.Ordinal)))
                return null;

            var ignored = Inspect("--icase-pathspecs", "ls-files", "--others",
                "--ignored", "--exclude-standard", "-z", "--", "*.cs", "*.csproj");
            if (!Succeeded(ignored) || ignored.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Any(path => !UnderBuildOutput(path)))
                return null;

            // The ratchet may name individual files. A policy outside the source coverage above must run uncached.
            if (SourceSizeRatchetPreflight.TryReadAuthority(worktreePath) is { } ceilings && ceilings.Any(ceiling =>
                    !ceiling.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                    !WorktreeDirtyTreeHasher.ValidPath(ceiling.RelativePath) || UnderBuildOutput(ceiling.RelativePath)))
                return null;

            // The scanner also resolves its own worktree manifest, independently of the project-home override.
            var settings = string.Join(':', AcceptanceManifestLocator.SearchedLocations(worktreePath, projectHomeDirectory)
                .Append(Path.Combine(worktreePath, TestCollectionGuardRules.ExemptionsRelativePath)).Select(HashOptionalFile));
            return GitRefFileResolver.TryResolve(worktreePath, "HEAD", out var currentHead) && currentHead == head &&
                GitRefFileResolver.TryResolve(worktreePath, mainRef, out var currentMain) && currentMain == main
                ? new(worktreePath, integrationBranch, head, main, projectHomeDirectory, settings) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool Succeeded(GitCli.GitResult result) => result.ProcessStarted && result.Succeeded && !result.DrainTimedOut;

    private static bool UnderBuildOutput(string path) =>
        path.Split('/').SkipLast(1).Any(segment => segment is "bin" or "obj");

    private static string HashOptionalFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return "missing";
        }
    }

    private sealed record InputKey(string WorktreePath, string IntegrationBranch, string Head, string Main,
        string? ProjectHomeDirectory, string Settings);

    private sealed class Entry(InputKey key, Task<DeveloperCompletionStructuralFindings> work, Lazy<bool> inputsStillMatch)
    {
        internal InputKey Key { get; } = key;
        internal Task<DeveloperCompletionStructuralFindings> Work { get; } = work;
        internal Lazy<bool> InputsStillMatch { get; } = inputsStillMatch;
        internal bool TimedOut { get; set; }
    }
}
