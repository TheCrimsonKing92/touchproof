using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneMembership
{
    private const string EmptyOwnedCollectionFilter =
        "FullyQualifiedName=Mcg.NoOwnedCollectionClasses&FullyQualifiedName!=Mcg.NoOwnedCollectionClasses";

    internal static Check BuildInfrastructureShardCheck(Check check, AcceptanceTestLane lane) =>
        new()
        {
            Name = $"{check.Name}: {lane.Name}",
            Type = check.Type,
            Command = check.Command,
            Project = check.Project,
            Arguments = [.. check.Arguments, "--filter", lane.Filter],
            Pattern = check.Pattern,
            FilePath = check.FilePath,
            TimeoutMinutes = check.TimeoutMinutes,
            Advisory = check.Advisory,
            Runner = check.Runner,
            EstimatedSerialSeconds = lane.EstimatedSerialSeconds,
            ExclusiveResourceKeys = lane.ExclusiveResourceKeys,
            RequiresBuildSystemChange = lane.RequiresBuildSystemChange,
            IsResolvedInfrastructureLane = true,
            AllowsEmptySelection = lane.AllowsEmptySelection,
            SelectedCosts = lane.SelectedCosts,
            PackerWallSeconds = lane.PackerWallSeconds
        };

    internal static bool TryGetPartitionId(Check check, out string partitionId, out string filter)
    {
        partitionId = string.Empty;
        filter = string.Empty;
        if (!check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(check.Project) ||
            !ProjectMatches(check.Project, InfrastructureTestsProject) ||
            !TryExtractFilter(check.Arguments, out filter))
        {
            return false;
        }

        var prefix = check.IsResolvedInfrastructureLane &&
                     check.Name.StartsWith(FocusedReverseDependentLaneSplitter.ShardNamePrefix, StringComparison.OrdinalIgnoreCase)
            ? FocusedReverseDependentLaneSplitter.ShardNamePrefix : DeclaredTestProjectCatalog.InfrastructureCheck + ": ";
        if (!check.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(check.Name[prefix.Length..]))
        {
            return false;
        }

        partitionId = AcceptanceArtifactFileNames.Slug(check.Name[prefix.Length..]);
        return true;
    }

    private static bool TryExtractFilter(IReadOnlyList<string> arguments, out string filter)
    {
        filter = string.Empty;
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (arguments[index].Equals("--filter", StringComparison.OrdinalIgnoreCase))
            {
                filter = arguments[index + 1];
                return !string.IsNullOrWhiteSpace(filter);
            }
        }

        return false;
    }

    internal static bool IsFilterlessCollectionOwner(AcceptanceTestLane lane) =>
        string.IsNullOrWhiteSpace(lane.Filter) && lane.OwnedCollections is { Count: > 0 };

    internal static IReadOnlyList<AcceptanceTestLane> LanesIncluding(
        IReadOnlyList<AcceptanceTestLane> lanes, string classFullName) =>
        lanes.Where(lane => Includes(lane, classFullName)).ToArray();

    internal static IReadOnlyList<string> MatchingIncludePatterns(AcceptanceTestLane lane, string classFullName)
    {
        var args = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
        var patterns = new List<string>();
        for (var index = 0; index + 1 < args.Length; index += 2)
        {
            if (args[index] == "--filter-class" && Matches(classFullName, args[index + 1]))
                patterns.Add(args[index + 1]);
        }
        return patterns;
    }

    internal static IReadOnlyList<AcceptanceTestLane> ResolveOwnedCollections(
        IReadOnlyList<AcceptanceTestLane> lanes, string worktreePath) =>
        lanes.All(lane => lane.OwnedCollections.Count == 0)
            ? lanes
            : ResolveOwnedCollections(lanes, AcceptanceTestClassSourceScanner.Scan(worktreePath));

    internal static IReadOnlyList<AcceptanceTestLane> ResolveOwnedCollections(
        IReadOnlyList<AcceptanceTestLane> lanes, IReadOnlyList<AcceptanceTestClassDescriptor> classes)
    {
        if (lanes.All(lane => lane.OwnedCollections.Count == 0)) return lanes;
        var result = lanes.ToArray();
        for (var index = 0; index < result.Length; index++)
        {
            var lane = result[index];
            if (!IsFilterlessCollectionOwner(lane)) continue;
            var members = classes.Where(item => item.Collection is not null &&
                    lane.OwnedCollections.Contains(item.Collection, StringComparer.Ordinal))
                .Select(item => item.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var filter = string.Join('|', members.Select(name => "FullyQualifiedName=" + name));
            // A blank filter would run the whole assembly when the collection has no scanned members.
            result[index] = lane with { Filter = filter.Length == 0 ? EmptyOwnedCollectionFilter : filter };
        }
        foreach (var entry in classes.OrderBy(item => item.FullName, StringComparer.Ordinal))
        {
            if (entry.Collection is null) continue;
            var ownerIndex = Array.FindIndex(result, lane => lane.OwnedCollections.Contains(entry.Collection, StringComparer.Ordinal));
            if (ownerIndex < 0) continue;
            var className = entry.FullName;
            if (ExplicitlyExcludes(result[ownerIndex], className))
            {
                if (!LanesIncluding(result, className).Any(lane =>
                        !lane.Name.Equals("Remainder", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Owned test class '{className}' has no named acceptance lane after its owner's explicit exclusion.");
            }
            else
            {
                if (!Includes(result[ownerIndex], className))
                {
                    result[ownerIndex] = result[ownerIndex] with
                    {
                        Filter = $"{result[ownerIndex].Filter}|FullyQualifiedName={className}"
                    };
                }
                if (!Includes(result[ownerIndex], className))
                    throw new InvalidDataException($"Owned test class '{className}' cannot be selected by its acceptance lane.");
            }
            for (var index = 0; index < result.Length; index++)
            {
                if (index == ownerIndex || !result[index].Name.Equals("Remainder", StringComparison.OrdinalIgnoreCase) ||
                    !Includes(result[index], className)) continue;
                result[index] = result[index] with
                {
                    Filter = $"{result[index].Filter}&FullyQualifiedName!={className}"
                };
            }
        }
        return result;
    }

    private static bool Includes(AcceptanceTestLane lane, string classFullName) =>
        CreateClassMatcher(lane)(classFullName);

    // Inventory callers translate each lane once rather than once for every candidate class.
    internal static Func<string, bool> CreateClassMatcher(AcceptanceTestLane lane)
    {
        if (IsFilterlessCollectionOwner(lane)) return _ => false;
        var args = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
        var included = new List<string>();
        var excluded = new List<string>();
        for (var index = 0; index < args.Length; index += 2)
        {
            if (index + 1 == args.Length)
                throw new InvalidDataException($"Lane '{lane.Name}' translated to an incomplete MTP filter.");
            switch (args[index])
            {
                case "--filter-class": included.Add(args[index + 1]); break;
                case "--filter-not-class": excluded.Add(args[index + 1]); break;
                case "--filter-not-trait": break;
                default: throw new InvalidDataException($"Lane '{lane.Name}' has unsupported MTP argument '{args[index]}'.");
            }
        }
        return CreateClassMatcher(included, excluded);
    }

    internal static Func<string, bool> CreateClassMatcher(IReadOnlyList<string> included, IReadOnlyList<string> excluded)
    {
        var includes = CompilePatterns(included);
        var excludes = CompilePatterns(excluded);
        return name => (included.Count == 0 || includes(name)) && !excludes(name);
    }

    private static Func<string, bool> CompilePatterns(IReadOnlyList<string> patterns)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var substrings = new List<string>();
        foreach (var pattern in patterns)
        {
            if (pattern.StartsWith('*') && pattern.EndsWith('*'))
                substrings.Add(pattern.Trim('*'));
            else
                exact.Add(pattern);
        }
        return name => exact.Contains(name) ||
            substrings.Any(value => name.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Matches(string classFullName, string pattern) =>
        pattern.StartsWith('*') && pattern.EndsWith('*')
            ? classFullName.Contains(pattern.Trim('*'), StringComparison.OrdinalIgnoreCase)
            : classFullName.Equals(pattern, StringComparison.Ordinal);

    private static bool ExplicitlyExcludes(AcceptanceTestLane lane, string classFullName)
    {
        var args = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
        for (var index = 0; index + 1 < args.Length; index += 2)
        {
            if (args[index] == "--filter-not-class" && Matches(classFullName, args[index + 1]))
                return true;
        }
        return false;
    }
}
