using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Mcg.TestAnalyzers.Tests;

internal sealed class WallClockManifest(string root, string dotnet, string configuration, string? artifacts)
{
    private const string TestSupportProject = "tests/Mcg.AgentOrchestrator.TestSupport/Mcg.AgentOrchestrator.TestSupport.csproj";
    private const string InfrastructureTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";

    internal static WallClockManifest ForTestHost(string root)
    {
        var ownOutput = new DirectoryInfo(AppContext.BaseDirectory);
        var assembly = typeof(WallClockManifest).Assembly;
        var isolatedBin = ownOutput.Parent?.Parent;
        var artifacts = isolatedBin?.Name == "bin" && ownOutput.Parent?.Name == assembly.GetName().Name
            ? isolatedBin.Parent!.FullName
            : null;
        var configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var dotnetDirectory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!;
        var dotnet = Path.Combine(dotnetDirectory.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return new WallClockManifest(root, dotnet, configuration, artifacts);
    }

    internal IReadOnlyList<string> Projects()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "config", "acceptance-manifest.json")));
        var projects = manifest.RootElement.GetProperty("checks").EnumerateArray()
            .Where(check => check.GetProperty("type").GetString() == "dotnet-test")
            .Select(check => check.GetProperty("project").GetString())
            .ToArray();
        if (projects.Length == 0 || projects.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("The acceptance manifest must name at least one dotnet-test project, with a path for every check.");

        return projects.Select(path =>
            {
                var relative = RepositoryPath(Path.GetFullPath(path!, root));
                if (!relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Expected a C# project for manifest dotnet-test entry '{path}'.");
                return relative;
            })
            .Append(TestSupportProject)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    internal async Task<IReadOnlyList<ClockOccurrence>> AnalyzeProject(string project, CancellationToken cancellationToken)
    {
        try
        {
            return await AnalyzeProjectCore(project, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException($"MCG0001 could not analyze manifest project '{project}': {error.Message}", error);
        }
    }

    private async Task<IReadOnlyList<ClockOccurrence>> AnalyzeProjectCore(string project, CancellationToken cancellationToken)
    {
        var projectPath = Path.Combine(root, project);
        using var evaluation = await EvaluateProject(projectPath, targetFramework: null, cancellationToken);
        var properties = evaluation.RootElement.GetProperty("Properties");
        var targetFrameworks = Read(properties, "TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (targetFrameworks.Length == 0)
            return await Compile(project, evaluation.RootElement, cancellationToken);

        var diagnostics = new List<ClockOccurrence>();
        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var framework in targetFrameworks)
        {
            using var target = await EvaluateProject(projectPath, framework, cancellationToken);
            var path = Read(target.RootElement.GetProperty("Properties"), "TargetPath");
            if (!targetPaths.Add(path))
                throw new InvalidDataException($"Framework '{framework}' shares build output '{path}' with another target framework.");
            diagnostics.AddRange(await Compile(project, target.RootElement, cancellationToken));
        }

        return diagnostics;
    }

    private async Task<JsonDocument> EvaluateProject(string project, string? targetFramework, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "msbuild", project, "-nologo", "-nodeReuse:false", "-target:AddImplicitDefineConstants",
            "-getProperty:TargetFramework,TargetFrameworks,LangVersion,DefineConstants,TargetPath,NetCoreTargetingPackRoot",
            "-getItem:Compile,Using,KnownFrameworkReference", $"-property:Configuration={configuration}"
        ];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (artifacts is not null)
            start.ArgumentList.Add($"-property:McgIsolatedArtifactsPath={artifacts}");
        if (targetFramework is not null)
            start.ArgumentList.Add($"-property:TargetFramework={targetFramework}");

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start MSBuild.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }

        var result = await output;
        var errorText = await errors;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MSBuild input evaluation exited {process.ExitCode}. {errorText}{result}");
        return JsonDocument.Parse(result);
    }

    private async Task<IReadOnlyList<ClockOccurrence>> Compile(string project, JsonElement evaluation, CancellationToken cancellationToken)
    {
        var properties = evaluation.GetProperty("Properties");
        var items = evaluation.GetProperty("Items");
        var targetPath = Read(properties, "TargetPath");
        if (!File.Exists(targetPath))
            throw new FileNotFoundException($"Build the manifest project in the same configuration and slot before enforcement. Missing '{targetPath}'.");
        if (!LanguageVersionFacts.TryParse(Read(properties, "LangVersion"), out var languageVersion))
            throw new InvalidDataException($"Unsupported C# language version '{Read(properties, "LangVersion")}'.");

        var symbols = Read(properties, "DefineConstants").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
        var options = new CSharpParseOptions(languageVersion, preprocessorSymbols: symbols);
        var trees = items.GetProperty("Compile").EnumerateArray()
            .Select(item => Read(item, "FullPath"))
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsSource(RepositoryPath(path)))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), options, path, cancellationToken: cancellationToken))
            .ToList();
        if (trees.Count == 0)
            throw new InvalidDataException("MSBuild evaluated no repository C# sources.");
        var imports = items.GetProperty("Using").EnumerateArray().Select(GlobalUsing);
        trees.Add(CSharpSyntaxTree.ParseText(string.Join("\n", imports), options, cancellationToken: cancellationToken));

        var framework = Read(properties, "TargetFramework").Split('-')[0];
        var pack = items.GetProperty("KnownFrameworkReference").EnumerateArray().Single(item =>
            Read(item, "Identity") == "Microsoft.NETCore.App" && Read(item, "TargetFramework") == framework);
        var referenceDirectory = Path.Combine(Read(properties, "NetCoreTargetingPackRoot"),
            Read(pack, "TargetingPackName"), Read(pack, "TargetingPackVersion"), "ref", framework);
        if (!Directory.Exists(referenceDirectory))
            throw new DirectoryNotFoundException($"Missing framework reference pack '{referenceDirectory}'.");

        // The consuming test host copies package dependencies (including Xunit.Assert) to its output.
        var referenceTarget = targetPath;
        if (project == TestSupportProject)
        {
            using var host = await EvaluateProject(Path.Combine(root, InfrastructureTestsProject), null, cancellationToken);
            referenceTarget = Read(host.RootElement.GetProperty("Properties"), "TargetPath");
            if (!File.Exists(referenceTarget))
                throw new FileNotFoundException($"Build the Infrastructure test host before analyzing TestSupport. Missing '{referenceTarget}'.");
        }

        var references = References(referenceTarget, referenceDirectory, Path.GetFileName(targetPath));
        var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(project), trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        return await WallClockDiagnostics.Collect(compilation, RepositoryPath, cancellationToken);
    }

    private readonly Dictionary<string, PortableExecutableReference[]> packs = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<MetadataReference> References(string targetPath, string referenceDirectory, string compiledFileName)
    {
        if (!packs.TryGetValue(referenceDirectory, out var framework))
        {
            framework = Directory.EnumerateFiles(referenceDirectory, "*.dll")
                .Order(StringComparer.Ordinal).Select(path => MetadataReference.CreateFromFile(path)).ToArray();
            packs.Add(referenceDirectory, framework);
        }

        var frameworkNames = framework.Select(reference => Path.GetFileNameWithoutExtension(reference.FilePath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in framework)
            yield return reference;

        var output = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(targetPath)!, "*.dll").Order(StringComparer.Ordinal))
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(path, targetPath) ||
                StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(path), compiledFileName))
                continue;

            AssemblyName identity;
            try
            {
                identity = AssemblyName.GetAssemblyName(path);
            }
            catch (BadImageFormatException)
            {
                continue;
            }

            if (!frameworkNames.Contains(identity.Name!) && output.Add(identity.FullName))
                yield return MetadataReference.CreateFromFile(path);
        }
    }

    private string RepositoryPath(string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Path '{path}' is outside the verified repository '{root}'.");
        return relative;
    }

    private static bool IsSource(string relativePath) =>
        !relativePath.Split('/').Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                               segment.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static string GlobalUsing(JsonElement item)
    {
        var name = Read(item, "Identity");
        var alias = Read(item, "Alias");
        if (alias.Length != 0)
            return $"global using {alias} = global::{name};";
        var modifier = Read(item, "Static").Equals("true", StringComparison.OrdinalIgnoreCase) ? "static " : "";
        return $"global using {modifier}global::{name};";
    }

    private static string Read(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
}
