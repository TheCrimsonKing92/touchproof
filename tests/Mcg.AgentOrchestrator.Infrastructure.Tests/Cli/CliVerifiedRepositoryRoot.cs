internal static class CliVerifiedRepositoryRoot
{
    internal const string VariableName = "MCG_ORCHESTRATOR_REPOSITORY_ROOT";

    internal static bool TryGetVerifiedRoot(out string root) =>
        TryGetVerifiedRoot(Environment.GetEnvironmentVariable(VariableName), out root);

    internal static bool TryGetVerifiedRoot(string? candidate, out string root)
    {
        root = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(candidate);
            var gitMarker = Path.Combine(fullPath, ".git");
            if (!Directory.Exists(fullPath) ||
                (!Directory.Exists(gitMarker) && !File.Exists(gitMarker)) ||
                !File.Exists(Path.Combine(fullPath, "Mcg.AgentOrchestrator.sln")) ||
                !Directory.Exists(Path.Combine(fullPath, "tests")))
                return false;

            root = fullPath;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string Resolve(Func<string, string?> readVariable)
    {
        var candidate = readVariable(VariableName);
        if (TryGetVerifiedRoot(candidate, out var root))
            return root;

        throw new DirectoryNotFoundException(
            $"Set {VariableName} to the absolute repository root under verification. Received '{candidate}'.");
    }

    internal static string Find() => Resolve(Environment.GetEnvironmentVariable);
}
