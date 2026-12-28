using System.Reflection;

internal static class FixtureProbeLocator
{
    internal static string? FindDirectory(Type anchor, string projectName, params string[] requiredFiles)
        => FindDirectory(Path.GetDirectoryName(anchor.Assembly.Location)!,
            anchor.Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
            projectName, requiredFiles);

    internal static string? FindDirectory(string closureDirectory, string configuration,
        string projectName, params string[] requiredFiles)
    {
        var location = Locate(closureDirectory, configuration, projectName, requiredFiles);
        return location.Directory;
    }

    internal static IReadOnlyList<string> TriedPaths(Type anchor, string projectName, params string[] requiredFiles)
        => TriedPaths(Path.GetDirectoryName(anchor.Assembly.Location)!,
            anchor.Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
            projectName, requiredFiles);

    internal static IReadOnlyList<string> TriedPaths(string closureDirectory, string configuration,
        string projectName, params string[] requiredFiles)
        => Locate(closureDirectory, configuration, projectName, requiredFiles).TriedPaths;

    internal static TestBuildOutputLocator.Location Locate(string closureDirectory, string configuration,
        string projectName, params string[] requiredFiles)
    {
        bool Complete(string directory) =>
            requiredFiles.All(name => File.Exists(Path.Combine(directory, name)));

        var output = TestBuildOutputLocator.Locate(projectName, configuration, closureDirectory, requiredFiles[0]);
        if (output.Directory is { } directory && Complete(directory))
            return output;

        // scripts/MtpTestRunner.psm1:21 identifies sealed managed-runner closures.
        if (!File.Exists(Path.Combine(closureDirectory, ".mcg-mtp-closure.json")))
            return new(null, output.TriedPaths);

        return new(Complete(closureDirectory) ? closureDirectory : null, [.. output.TriedPaths, closureDirectory]);
    }
}
