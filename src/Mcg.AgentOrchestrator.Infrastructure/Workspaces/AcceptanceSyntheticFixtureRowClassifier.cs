namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceSyntheticFixtureRowClassifier
{
    private const string AssemblyCleanupMarker = "[Test Assembly Cleanup Failure (";

    internal static bool IsAssemblyCleanupRowName(string? rawName) =>
        rawName?.Trim().StartsWith(AssemblyCleanupMarker, StringComparison.Ordinal) == true;

    internal static bool IsAssemblyCleanupIdentity(string? identity) =>
        identity?.Trim().Contains(AssemblyCleanupMarker, StringComparison.Ordinal) == true;

    // The resolver uses class.method when a TRX row has a declared test method.
    internal static bool IsUnclassifiedFixtureRow(string? identity) =>
        identity?.TrimStart().StartsWith('[') == true && !IsAssemblyCleanupIdentity(identity);

    internal static bool IsSyntheticIdentity(string? identity) =>
        IsAssemblyCleanupIdentity(identity) || IsUnclassifiedFixtureRow(identity);

    internal static bool AreAllAssemblyCleanup(IReadOnlyList<string>? identities) =>
        identities is { Count: > 0 } && identities.All(IsAssemblyCleanupIdentity);
}
