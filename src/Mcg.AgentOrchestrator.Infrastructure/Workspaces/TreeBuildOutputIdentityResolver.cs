using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class TreeBuildOutputIdentityResolver
{
    internal static async Task<TreeBuildOutputIdentity?> ResolveAsync(string[] buildArguments,
        DotnetBuildEnvironment environment, string worktree, IReadOnlyList<DeclaredToolHome>? toolHomes,
        CancellationToken cancellationToken, Func<string[], CancellationToken, Task<string?>>? runProbe = null)
    {
        var arguments = AcceptanceCheckCommandBuilder.WithBuildEnvironmentArguments(buildArguments, environment);
        if (arguments.Length < 3 || arguments[0] != "dotnet" || arguments[1] != "build" ||
            arguments[2].StartsWith('-') || arguments[2].StartsWith('@')) return null;
        var target = Path.GetFullPath(arguments[2], worktree);
        if (!File.Exists(target)) return null;
        var properties = DotnetBaseBuildCacheIdentityResolver.EvaluationArguments(buildArguments, environment.Arguments);
        if (properties is null) return null;

        // Only relocate the output-root argument. All other effective values stay in their original order.
        var artifactSwitch = Array.IndexOf(arguments, "--artifacts-path");
        if (artifactSwitch < 3 || artifactSwitch >= arguments.Length - 1 ||
            arguments[artifactSwitch + 1] != environment.ArtifactsPath ||
            Array.LastIndexOf(arguments, "--artifacts-path") != artifactSwitch) return null;
        arguments[2] = target;
        arguments[artifactSwitch + 1] = "<artifacts>";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            string[] projects = [target];
            if (Path.GetExtension(target) is ".sln" or ".slnx")
            {
                // MSBuild's -getProperty accepts projects only. Use the solution's declared project inventory.
                var listing = await RunProbeAsync(["sln", target, "list"]).ConfigureAwait(false);
                var lines = listing?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (lines is not { Length: > 2 } || !lines[1].All(character => character == '-')) return null;
                projects = lines.Skip(2).Select(project => Path.GetFullPath(
                    project.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(target)!)).ToArray();
            }

            (string Configuration, string Sdk)? identity = null;
            foreach (var project in projects)
            {
                if (!Path.GetExtension(project).EndsWith("proj", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(project)) return null;
                var evaluated = await RunProbeAsync(["msbuild", project, .. properties,
                    "-getProperty:Configuration,NETCoreSdkVersion", "-nologo"]).ConfigureAwait(false);
                if (evaluated is null) return null;
                using var json = JsonDocument.Parse(evaluated);
                var configuration = ReadProperty(json.RootElement, "Configuration");
                var sdk = ReadProperty(json.RootElement, "NETCoreSdkVersion");
                if (string.IsNullOrWhiteSpace(configuration) || string.IsNullOrWhiteSpace(sdk)) return null;
                if (identity is { } value && value != (configuration, sdk)) return null;
                identity = (configuration, sdk);
            }

            return identity is { } selected ? new TreeBuildOutputIdentity(arguments, selected.Configuration, selected.Sdk,
                RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString()) : null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        Task<string?> RunProbeAsync(string[] command) =>
            runProbe is not null ? runProbe(command, probe.Token) :
            RunDotnetProbeAsync("dotnet", command, worktree, probe.Token,
                start => AcceptanceHermeticEnvironment.ConfigureHermeticVerificationEnvironment(
                    start.Environment, worktree, environment.RootPath, toolHomes));
    }

    internal static async Task<string?> RunDotnetProbeAsync(string executable, string[] command, string worktree,
        CancellationToken cancellationToken, Action<ProcessStartInfo> configureStart)
    {
        var result = await WorkerProcessRunner.RunBoundedDirectAsync(
            new(executable, command, worktree, TimeSpan.FromSeconds(10)), 64 * 1024, cancellationToken,
            TimeProvider.System, null, null, configureStart).ConfigureAwait(false);
        return result is { ExitCode: 0, TimedOut: false, CaptureLimited: false } ? result.StandardOutput : null;
    }

    internal static bool MatchesCompilerProperties(string evaluated, TreeBuildOutputIdentity identity)
    {
        using var json = JsonDocument.Parse(evaluated);
        return string.Equals(ReadProperty(json.RootElement, "Configuration"), identity.Configuration, StringComparison.Ordinal) &&
            string.Equals(ReadProperty(json.RootElement, "NETCoreSdkVersion"), identity.SdkVersion, StringComparison.Ordinal);
    }

    private static string? ReadProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Properties", out var properties) &&
        properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
