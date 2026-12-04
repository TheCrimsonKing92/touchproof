namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum StateSchemaCompatibilityKind
{
    Undeclared,
    Expand,
    Breaking
}

internal sealed class StateSchemaCompatibility
{
    private StateSchemaCompatibility(StateSchemaCompatibilityKind kind, string? reason)
    {
        Kind = kind;
        Reason = reason;
    }

    internal StateSchemaCompatibilityKind Kind { get; }
    internal string? Reason { get; }

    internal static StateSchemaCompatibility Expand { get; } = new(StateSchemaCompatibilityKind.Expand, null);

    internal static StateSchemaCompatibility Breaking(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(StateSchemaCompatibilityKind.Breaking, reason);
    }
}
