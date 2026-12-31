using System.IO.Enumeration;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReverseDependencyEvidenceGateClasses
{
    internal static IReadOnlyList<string> Read(string worktree, IReadOnlyList<string> changedFiles,
        string? projectHomeDirectory, SelectionSourceTexts? sourceTexts = null)
        => Read(worktree, changedFiles, projectHomeDirectory, sourceTexts, AcceptanceLaneMembership.CreateClassMatcher);

    internal static IReadOnlyList<string> Read(string worktree, IReadOnlyList<string> changedFiles,
        string? projectHomeDirectory, SelectionSourceTexts? sourceTexts,
        Func<AcceptanceTestLane, Func<string, bool>> createMatcher)
    {
        var settings = AcceptanceGateEngineSettings.Load(worktree, projectHomeDirectory);
        var checks = GoalAcceptanceVerifier.CreateEffectiveGatePlan(worktree, changedFiles, settings, projectHomeDirectory,
                AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, worktree, sourceTexts), sourceTexts: sourceTexts).Checks
            .Where(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase)).ToArray();
        var inventories = new Dictionary<string, IReadOnlyList<AcceptanceTestClassDescriptor>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var root = Path.GetFullPath(worktree);
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in checks.GroupBy(check => check.Project, StringComparer.OrdinalIgnoreCase))
        {
            var predicates = group.Select(check => BuildPredicate(check.Arguments, createMatcher)).ToArray();
            var projects = group.Key is { Length: > 0 } project ? new[] { project } :
                GoalAcceptanceVerifier.DiscoverTrustedTestProjects(worktree);
            foreach (var projectPath in projects)
            {
                var key = Path.GetFullPath(projectPath.Replace('\\', '/'), root);
                if (!inventories.TryGetValue(key, out var inventory))
                {
                    inventory = sourceTexts is null
                        ? AcceptanceTestClassSourceScanner.ScanProject(worktree, projectPath)
                        : AcceptanceTestClassSourceScanner.ScanProject(worktree, projectPath, sourceTexts);
                    inventories.Add(key, inventory);
                }
                foreach (var item in inventory)
                    if (predicates.Any(matches => matches(item.FullName))) classes.Add(item.FullName);
            }
        }
        return classes.Order(StringComparer.Ordinal).ToArray();
    }

    private static Func<string, bool> BuildPredicate(IReadOnlyList<string> arguments,
        Func<AcceptanceTestLane, Func<string, bool>> createMatcher)
    {
        var filters = new List<Func<string, bool>>();
        var included = new ClassPatterns();
        var excluded = new ClassPatterns();
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument is not ("--filter" or "--filter-class" or "--filter-not-class")) continue;
            if (++index == arguments.Count)
            {
                filters.Add(_ => throw new InvalidDataException("Incomplete gate class filter."));
                break;
            }
            if (argument == "--filter")
            {
                // Earlier checks and filters can short-circuit before a malformed filter is reached.
                try
                {
                    filters.Add(createMatcher(new AcceptanceTestLane("evidence cost", arguments[index])));
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
                {
                    var failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                    filters.Add(_ => { failure.Throw(); return false; });
                }
            }
            else (argument == "--filter-class" ? included : excluded).Add(arguments[index]);
        }
        return name => filters.All(matches => matches(name)) &&
            (included.IsEmpty || included.Matches(name)) && !excluded.Matches(name);
    }

    private sealed class ClassPatterns
    {
        private readonly HashSet<string> exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> expressions = [];

        internal bool IsEmpty => exact.Count == 0 && expressions.Count == 0;

        internal void Add(string pattern)
        {
            if (pattern.Length == 0 || pattern.AsSpan().ContainsAny("*?\\<>\""))
                expressions.Add(pattern);
            else
                exact.Add(pattern);
        }

        internal bool Matches(string name) => exact.Contains(name) ||
            expressions.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name));
    }
}
