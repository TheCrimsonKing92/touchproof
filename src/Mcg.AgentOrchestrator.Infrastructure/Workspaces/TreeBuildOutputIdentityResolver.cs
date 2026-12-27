using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.TreeBuildOutputNotAttemptedReason;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record TreeBuildOutputIdentityResolution
{
    private TreeBuildOutputIdentityResolution(TreeBuildOutputIdentity? identity, string? failureReason,
        string? failureDetail) => (Identity, FailureReason, FailureDetail) = (identity, failureReason, failureDetail);

    internal TreeBuildOutputIdentity? Identity { get; }
    internal string? FailureReason { get; }
    internal string? FailureDetail { get; }

    internal static TreeBuildOutputIdentityResolution Resolved(TreeBuildOutputIdentity identity) => new(identity, null, null);
    internal static TreeBuildOutputIdentityResolution Refused(string reason, string? detail = null) => new(null, reason, detail);
}

internal sealed record TreeBuildOutputProbeResult
{
    private TreeBuildOutputProbeResult(string? output, string? failureReason, string? failureDetail) =>
        (Output, FailureReason, FailureDetail) = (output, failureReason, failureDetail);

    internal string? Output { get; }
    internal string? FailureReason { get; }
    internal string? FailureDetail { get; }

    internal static TreeBuildOutputProbeResult Completed(string output) => new(output, null, null);
    internal static TreeBuildOutputProbeResult Failed(string reason, string? detail = null) => new(null, reason, detail);
}

internal static class TreeBuildOutputIdentityResolver
{
    internal static async Task<TreeBuildOutputIdentity?> ResolveAsync(string[] buildArguments,
        DotnetBuildEnvironment environment, string worktree, IReadOnlyList<DeclaredToolHome>? toolHomes,
        CancellationToken cancellationToken, Func<string[], CancellationToken, Task<string?>>? runProbe = null)
    {
        var result = await ResolveDetailedAsync(buildArguments, environment, worktree, toolHomes, cancellationToken,
            runProbe is null ? null : async (command, token) =>
            {
                var output = await runProbe(command, token).ConfigureAwait(false);
                return output is null ? TreeBuildOutputProbeResult.Failed(IdentityUnresolved) :
                    TreeBuildOutputProbeResult.Completed(output);
            }).ConfigureAwait(false);
        return result.Identity;
    }

    internal static async Task<TreeBuildOutputIdentityResolution> ResolveDetailedAsync(string[] buildArguments,
        DotnetBuildEnvironment environment, string worktree, IReadOnlyList<DeclaredToolHome>? toolHomes,
        CancellationToken cancellationToken, Func<string[], CancellationToken, Task<TreeBuildOutputProbeResult>>? runProbe = null,
        TimeSpan? deadline = null)
    {
        var arguments = AcceptanceCheckCommandBuilder.WithBuildEnvironmentArguments(buildArguments, environment);
        if (arguments.Length < 3 || arguments[0] != "dotnet" || arguments[1] != "build" ||
            arguments[2].StartsWith('-') || arguments[2].StartsWith('@'))
            return TreeBuildOutputIdentityResolution.Refused(IdentityBuildArgumentsShape);
        var target = Path.GetFullPath(arguments[2], worktree);
        var relativeTarget = Path.GetRelativePath(worktree, target).Replace('\\', '/');
        if (Path.IsPathRooted(relativeTarget) || relativeTarget.StartsWith("..", StringComparison.Ordinal))
            return TreeBuildOutputIdentityResolution.Refused("not-attempted:identity-target-outside-worktree");
        if (!File.Exists(target)) return TreeBuildOutputIdentityResolution.Refused(IdentityTargetMissing);
        var properties = DotnetBaseBuildCacheIdentityResolver.EvaluationArguments(buildArguments, environment.Arguments);
        if (properties is null) return TreeBuildOutputIdentityResolution.Refused(IdentityEvaluationArguments);

        // Relocate only the target and the artifacts root. Preserve all other arguments.
        var artifactSwitch = Array.IndexOf(arguments, "--artifacts-path");
        if (artifactSwitch < 3 || artifactSwitch >= arguments.Length - 1 ||
            arguments[artifactSwitch + 1] != environment.ArtifactsPath ||
            Array.LastIndexOf(arguments, "--artifacts-path") != artifactSwitch)
            return TreeBuildOutputIdentityResolution.Refused(IdentityArtifactsPathSwitch);
        arguments[2] = relativeTarget;
        arguments[artifactSwitch + 1] = "<artifacts>";

        using var overallDeadline = new CancellationTokenSource(deadline ?? TimeSpan.FromSeconds(30));
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(overallDeadline.Token, cancellationToken);
        try
        {
            string[] projects = [target];
            if (Path.GetExtension(target) is ".sln" or ".slnx")
            {
                // MSBuild's -getProperty accepts projects only. Use the solution's declared project inventory.
                var listing = await RunProbeAsync(["sln", target, "list"]).ConfigureAwait(false);
                if (listing.Output is not { } output)
                    return TreeBuildOutputIdentityResolution.Refused(listing.FailureReason!,
                        WithProbeLabel("sln-list", listing.FailureDetail));
                var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 2 || !lines[1].All(character => character == '-'))
                    return TreeBuildOutputIdentityResolution.Refused(IdentitySolutionListing);
                projects = lines.Skip(2).Select(project => Path.GetFullPath(
                    project.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(target)!)).ToArray();
            }

            (string Configuration, string Sdk)? identity = null;
            foreach (var project in projects)
            {
                if (!Path.GetExtension(project).EndsWith("proj", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(project)) return TreeBuildOutputIdentityResolution.Refused(IdentityProjectFile);
                var evaluated = await RunProbeAsync(["msbuild", project, .. properties,
                    "-getProperty:Configuration,NETCoreSdkVersion", "-nologo"]).ConfigureAwait(false);
                if (evaluated.Output is not { } output)
                    return TreeBuildOutputIdentityResolution.Refused(evaluated.FailureReason!,
                        WithProbeLabel($"msbuild {Path.GetRelativePath(worktree, project)}", evaluated.FailureDetail));
                using var json = JsonDocument.Parse(output);
                var configuration = ReadProperty(json.RootElement, "Configuration");
                var sdk = ReadProperty(json.RootElement, "NETCoreSdkVersion");
                if (string.IsNullOrWhiteSpace(configuration) || string.IsNullOrWhiteSpace(sdk))
                    return TreeBuildOutputIdentityResolution.Refused(IdentityEvaluatedPropertiesBlank);
                if (identity is { } value && value != (configuration, sdk))
                    return TreeBuildOutputIdentityResolution.Refused(IdentityEvaluatedPropertiesConflict);
                identity = (configuration, sdk);
            }

            if (identity is not { } selected)
                return TreeBuildOutputIdentityResolution.Refused(IdentityNoProjectEvaluated);
            return TreeBuildOutputIdentityResolution.Resolved(new(arguments, selected.Configuration, selected.Sdk,
                RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString()));
        }
        catch (OperationCanceledException) when (overallDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return TreeBuildOutputIdentityResolution.Refused(IdentityProbeTimeout);
        }

        Task<TreeBuildOutputProbeResult> RunProbeAsync(string[] command) =>
            runProbe is not null ? runProbe(command, probe.Token) :
            RunDotnetProbeDetailedAsync("dotnet", command, worktree, probe.Token,
                start => AcceptanceHermeticEnvironment.ConfigureHermeticVerificationEnvironment(
                    start.Environment, worktree, environment.RootPath, toolHomes));
    }

    internal static async Task<string?> RunDotnetProbeAsync(string executable, string[] command, string worktree,
        CancellationToken cancellationToken, Action<ProcessStartInfo> configureStart)
        => (await RunDotnetProbeDetailedAsync(executable, command, worktree, cancellationToken, configureStart)
            .ConfigureAwait(false)).Output;

    private static async Task<TreeBuildOutputProbeResult> RunDotnetProbeDetailedAsync(string executable, string[] command,
        string worktree, CancellationToken cancellationToken, Action<ProcessStartInfo> configureStart)
    {
        var result = await WorkerProcessRunner.RunBoundedDirectAsync(
            new(executable, command, worktree, TimeSpan.FromSeconds(10)), 64 * 1024, cancellationToken,
            TimeProvider.System, null, null, configureStart).ConfigureAwait(false);
        return Classify(result);
    }

    internal static TreeBuildOutputProbeResult Classify(WorkerProcessRunResult result) => result switch
    {
        { TimedOut: true } => TreeBuildOutputProbeResult.Failed(IdentityProbeTimeout),
        { CaptureLimited: true } => TreeBuildOutputProbeResult.Failed(IdentityProbeCaptureLimited),
        { ExitCode: not 0 } => TreeBuildOutputProbeResult.Failed(IdentityProbeNonzeroExit,
            $"exit={result.ExitCode.ToString(CultureInfo.InvariantCulture)}; stderr={BoundProbeStderr(result.StandardError)}"),
        _ => TreeBuildOutputProbeResult.Completed(result.StandardOutput),
    };

    private static string? WithProbeLabel(string probe, string? detail) =>
        string.IsNullOrEmpty(detail) ? null : $"probe={probe}; {detail}";

    private static string BoundProbeStderr(string? stderr)
    {
        const int limit = 300;
        stderr ??= string.Empty;
        return OneLineText.Flatten(stderr[..Math.Min(stderr.Length, limit)]);
    }

    internal static bool MatchesCompilerProperties(string evaluated, TreeBuildOutputIdentity identity, out string? targetPath)
    {
        using var json = JsonDocument.Parse(evaluated);
        targetPath = ReadProperty(json.RootElement, "TargetPath");
        return string.Equals(ReadProperty(json.RootElement, "Configuration"), identity.Configuration, StringComparison.Ordinal) &&
            string.Equals(ReadProperty(json.RootElement, "NETCoreSdkVersion"), identity.SdkVersion, StringComparison.Ordinal);
    }

    private static string? ReadProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Properties", out var properties) &&
        properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
