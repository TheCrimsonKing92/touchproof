namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum StateSchemaCompatibilityKind
{
    Undeclared,
    Expand,
    Breaking
}

internal sealed class StateSchemaCompatibility
{
    private StateSchemaCompatibility(
        StateSchemaCompatibilityKind kind, string? reason, IReadOnlyList<StateSchemaColumnSeed> seeds)
    {
        Kind = kind;
        Reason = reason;
        Seeds = seeds;
    }

    internal StateSchemaCompatibilityKind Kind { get; }
    internal string? Reason { get; }
    internal IReadOnlyList<StateSchemaColumnSeed> Seeds { get; }

    internal static StateSchemaCompatibility Expand { get; } = new(StateSchemaCompatibilityKind.Expand, null, []);

    internal static bool RequiresQuiescence(IEnumerable<StateSchemaCompatibilityKind?>? pendingStepKinds) =>
        pendingStepKinds is null || pendingStepKinds.Any(kind => kind != StateSchemaCompatibilityKind.Expand);

    internal static StateSchemaCompatibility ExpandAddingColumns(params StateSchemaColumnSeed[] seeds)
    {
        ArgumentNullException.ThrowIfNull(seeds);
        if (seeds.Length == 0)
            throw new ArgumentException("Declare a seed for each added column.", nameof(seeds));

        var declarations = new List<StateSchemaColumnSeed>(seeds.Length);
        foreach (var seed in seeds)
        {
            ArgumentNullException.ThrowIfNull(seed);
            if (declarations.Any(existing => existing.Targets(seed.Table, seed.Column)))
                throw new ArgumentException($"Multiple seed declarations for {seed.Table}.{seed.Column}.", nameof(seeds));
            declarations.Add(seed);
        }

        return new(StateSchemaCompatibilityKind.Expand, null, declarations.AsReadOnly());
    }

    internal static StateSchemaCompatibility Breaking(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(StateSchemaCompatibilityKind.Breaking, reason, []);
    }
}
