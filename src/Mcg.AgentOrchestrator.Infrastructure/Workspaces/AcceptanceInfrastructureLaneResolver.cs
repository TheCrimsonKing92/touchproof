using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Owns infrastructure lane expansion for measured execution and stable coverage identity.
internal static class AcceptanceInfrastructureLaneResolver
{
    internal static AcceptanceSelectedLaneCostInputs? ResolveSelectedCosts(
        string worktreePath, AcceptanceBalancedLanePoolSettings? pool, AcceptanceBalancedLaneExpansion expansion,
        IEnumerable<Check> checks)
    {
        var broadCheck = checks.FirstOrDefault(AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck);
        if (broadCheck is null) return null;
        var medians = expansion.ClassMedians ?? AcceptanceClassDurationHistoryStore.ReadMedians(
            worktreePath, pool?.HistoryWindow ?? new AcceptanceBalancedLanePoolSettings().HistoryWindow);
        return new(medians, lane => AcceptanceLaneDurationStore.ResolveSortSeconds(
            GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broadCheck, lane)), pool);
    }

    internal static AcceptanceBalancedLaneExpansion ResolveExecution(
        AcceptanceGateEngineSettings settings, string worktreePath, bool excludeFullVerificationOnly = true)
    {
        if (settings.BalancedLanePool is not { } pool)
            return new(AcceptanceLaneMembership.ResolveOwnedCollections(settings.InfrastructureTestLanes, worktreePath), null);
        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(worktreePath, pool.HistoryWindow,
            out var failureReason, out var launchCosts);
        var medians = inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Seconds, StringComparer.Ordinal);
        var expansion = AcceptanceBalancedLaneExpander.Expand(settings.InfrastructureTestLanes,
            ResolveClassCensus(settings, worktreePath), medians, pool, inputs, launchCosts.IsEmpty ? null : launchCosts,
            excludeFullVerificationOnly);
        return expansion with { Layout = expansion.Layout! with { HistoryReadFailure = failureReason }, ClassMedians = medians };
    }

    internal static AcceptanceBalancedLaneExpansion ResolveIdentity(
        AcceptanceGateEngineSettings settings, string worktreePath, SelectionSourceTexts? sourceTexts = null)
    {
        if (settings.BalancedLanePool is not { } pool)
            return sourceTexts is null ? ResolveExecution(settings, worktreePath) : new(
                settings.InfrastructureTestLanes.All(lane => lane.OwnedCollections.Count == 0)
                    ? settings.InfrastructureTestLanes
                    : AcceptanceLaneMembership.ResolveOwnedCollections(settings.InfrastructureTestLanes,
                        AcceptanceTestClassSourceScanner.Scan(worktreePath, sourceTexts)), null);

        // Identity binds each group's coverage before history can affect scheduling.
        var classes = ResolveClassCensus(settings, worktreePath, sourceTexts);
        var (handLanes, members, constraints) = AcceptanceBalancedLaneExpander.Partition(
            settings.InfrastructureTestLanes, classes, pool);
        var lanes = handLanes.ToList();
        foreach (var constraint in pool.IsolationConstraints ?? [])
        {
            var group = constraints[constraint.Name];
            if (group.Count > 0)
                lanes.Add(AcceptanceBalancedLaneExpander.CreateMemberLane($"{constraint.Name} 1",
                    group.Select(item => item.FullName), pool, constraint.ExclusiveResourceKeys,
                    requiresBuildSystemChange: constraint.RequiresBuildSystemChange));
        }
        if (members.Count > 0)
            lanes.Add(AcceptanceBalancedLaneExpander.CreateMemberLane($"{pool.LaneNamePrefix} 1",
                members.Select(item => item.FullName), pool, pool.ExclusiveResourceKeys));
        lanes.Add(AcceptanceBalancedLaneExpander.CreateResidualLane(classes, pool));
        return new(lanes, null);
    }

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ResolveClassCensus(
        AcceptanceGateEngineSettings settings, string worktreePath, SelectionSourceTexts? sourceTexts = null)
    {
        var project = settings.DeclaredDotnetTestChecks
            .FirstOrDefault(AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck)?.Project;
        if (project is null || !File.Exists(Path.Combine(worktreePath, project)))
            return sourceTexts is null ? AcceptanceTestClassSourceScanner.Scan(worktreePath) :
                AcceptanceTestClassSourceScanner.Scan(worktreePath, sourceTexts);

        // The broad check runs only its own assembly. Extracted test projects run as separate checks.
        var projectPath = Path.GetFullPath(project, worktreePath);
        var files = ImpactReplayChangedSourceRouting.ReadTestProject(projectPath)?.Sources.ToArray() ?? [];
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return AcceptanceTestClassSourceScanner.ScanWithLaneConstants(worktreePath, files, sourceTexts,
            new HashSet<string>(pathComparer) { Path.GetDirectoryName(projectPath)! }, testProjectPath: projectPath);
    }
}
