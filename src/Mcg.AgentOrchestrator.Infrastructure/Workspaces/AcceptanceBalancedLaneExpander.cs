namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceBalancedLaneExpander
{
    internal static bool IsConstrained(AcceptanceTestLane lane) => lane.ExclusiveResourceKeys.Count > 0 ||
        lane.OwnedCollections.Count > 0 || lane.RequiresBuildSystemChange ||
        AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).Contains("--filter-not-trait");

    internal static AcceptanceBalancedLaneExpansion Expand(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes, IReadOnlyDictionary<string, double> medians,
        AcceptanceBalancedLanePoolSettings settings,
        IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>? modelInputs = null,
        AcceptanceClassLaunchCosts? launchCosts = null, bool excludeFullVerificationOnly = true)
    {
        var (handLanes, pool, constraints) = Partition(lanes, classes, settings);
        var isolated = (settings.IsolationConstraints ?? []).SelectMany(constraint =>
            AcceptanceBalancedLanePacker.Pack(constraints[constraint.Name], medians, new AcceptanceBalancedLanePoolSettings
            {
                LaneCount = constraint.LaneCount,
                LaneNamePrefix = constraint.Name,
                ResidualLaneName = settings.ResidualLaneName,
                HistoryWindow = settings.HistoryWindow,
                DefaultClassSecondsWhenNoHistory = settings.DefaultClassSecondsWhenNoHistory
            }, modelInputs, launchCosts).Lanes.Select(lane => CreateMemberLane(lane.Name, lane.Members, settings,
                constraint.ExclusiveResourceKeys, lane.PredictedSeconds, constraint.RequiresBuildSystemChange,
                excludeFullVerificationOnly) with
                { PackerWallSeconds = lane.PredictedWallSeconds }));
        var layout = AcceptanceBalancedLanePacker.Pack(pool, medians, settings, modelInputs, launchCosts);
        var balanced = layout.Lanes.Select(lane => CreateMemberLane(lane.Name, lane.Members, settings,
            settings.ExclusiveResourceKeys, lane.PredictedSeconds, excludeFullVerificationOnly: excludeFullVerificationOnly) with
            { PackerWallSeconds = lane.PredictedWallSeconds });
        return new([.. handLanes, .. isolated, .. balanced, CreateResidualLane(classes, settings, excludeFullVerificationOnly)], layout);
    }

    internal static (AcceptanceTestLane[] HandLanes, List<AcceptanceTestClassDescriptor> Pool,
        Dictionary<string, List<AcceptanceTestClassDescriptor>> Constraints) Partition(
        IReadOnlyList<AcceptanceTestLane> lanes, IReadOnlyList<AcceptanceTestClassDescriptor> classes,
        AcceptanceBalancedLanePoolSettings settings)
    {
        settings.Validate(lanes);
        var constrained = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, classes)
            .Where(lane => IsConstrained(lane) &&
                !settings.PoolEligibleLaneNames.Contains(lane.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        var pool = new List<AcceptanceTestClassDescriptor>();
        var constraints = (settings.IsolationConstraints ?? []).ToDictionary(constraint => constraint.Name,
            _ => new List<AcceptanceTestClassDescriptor>(), StringComparer.Ordinal);
        var orderedClasses = classes.DistinctBy(item => item.FullName)
            .OrderBy(item => item.FullName, StringComparer.Ordinal).ToArray();
        foreach (var item in orderedClasses)
        {
            var owners = AcceptanceLaneMembership.LanesIncluding(constrained, item.FullName);
            if (item.Constraint is { } name)
            {
                if (!constraints.TryGetValue(name, out var members))
                    throw new InvalidDataException($"Test class '{item.FullName}' declares unconfigured isolation constraint '{name}'.");
                if (owners.Count > 0)
                    throw new InvalidDataException($"Test class '{item.FullName}' declares isolation constraint '{name}' and belongs to hand-written constrained lane '{owners[0].Name}'.");
                members.Add(item);
                continue;
            }
            if (owners.Count > 1) throw new InvalidDataException($"Test class '{item.FullName}' has multiple constrained lanes.");
            if (owners.Count == 0) pool.Add(item);
        }
        var collections = orderedClasses.Where(item => item.Collection is not null)
            .GroupBy(AcceptanceBalancedLanePacker.CollectionGroup);
        foreach (var collection in collections)
        {
            if (!collection.Any(item => item.Constraint is not null) ||
                collection.Select(item => item.Constraint).Distinct(StringComparer.Ordinal).Count() == 1) continue;
            var placements = collection.Select(item => $"'{item.FullName}' → '{item.Constraint ?? settings.LaneNamePrefix}'");
            var exception = new InvalidDataException(
                $"Collection '{collection.Key.Collection}' has conflicting isolation destinations: {string.Join(", ", placements)}.");
            var constrainedDestinations = collection.Select(item => item.Constraint).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToArray();
            var offendingClasses = constrainedDestinations.Length == 1
                ? collection.Where(item => item.Constraint != constrainedDestinations[0])
                : collection;
            throw AcceptanceIsolationConflictData.Attach(exception, collection.Key.Collection!,
                offendingClasses.Select(item => item.FullName));
        }
        return (constrained, pool, constraints);
    }

    internal static AcceptanceTestLane CreateResidualLane(IReadOnlyList<AcceptanceTestClassDescriptor> classes,
        AcceptanceBalancedLanePoolSettings settings, bool excludeFullVerificationOnly = true)
    {
        // Complement the scanner, not hand-maintained fragments: every missed class runs,
        // including a class missed inside a constrained lane's explicit exclusions.
        var residual = string.Join('&', classes.Select(item => "FullyQualifiedName!=" + item.FullName)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        // A sentinel exclusion selects everything when there are no scanned or constrained classes.
        if (residual.Length == 0) residual = "FullyQualifiedName!=Mcg.NoScannedInfrastructureClasses";
        return CreateLane(settings.ResidualLaneName, residual, settings, settings.ExclusiveResourceKeys, excludeFullVerificationOnly) with
            { AllowsEmptySelection = true };
    }

    internal static AcceptanceTestLane CreateMemberLane(string name, IEnumerable<string> members,
        AcceptanceBalancedLanePoolSettings settings, IReadOnlyList<string> exclusiveResourceKeys,
        double predictedSeconds = 0, bool requiresBuildSystemChange = false, bool excludeFullVerificationOnly = true) =>
        CreateLane(name, string.Join('|', members.Select(member => "FullyQualifiedName=" + member)),
            settings, exclusiveResourceKeys, excludeFullVerificationOnly, predictedSeconds) with
            { RequiresBuildSystemChange = requiresBuildSystemChange };

    private static AcceptanceTestLane CreateLane(string name, string filter,
        AcceptanceBalancedLanePoolSettings settings, IReadOnlyList<string> exclusiveResourceKeys,
        bool excludeFullVerificationOnly, double predictedSeconds = 0)
    {
        var exclusions = excludeFullVerificationOnly ? settings.TraitExclusions :
            settings.TraitExclusions.Where(expression => !AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(
                AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(expression).ToArray(), "Category=FullVerificationOnly")).ToArray();
        return new(name, exclusions.Count == 0 ? filter : $"({filter})&{string.Join('&', exclusions)}", predictedSeconds)
            { ExclusiveResourceKeys = exclusiveResourceKeys };
    }
}
