using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum SoloRepairSelectionOutcome { Indeterminate, Matched, ZeroSelection }

internal sealed record SoloRepairSelectionResult(SoloRepairSelectionOutcome Outcome, IReadOnlyList<string> FilterArguments);

internal static class SoloRepairSelectionProbe
{
    internal static SoloRepairSelectionResult Probe(string checkout, string project, string normalizedIdentity, TimeSpan timeout)
    {
        var indeterminate = new SoloRepairSelectionResult(SoloRepairSelectionOutcome.Indeterminate, []);
        var separator = normalizedIdentity.LastIndexOf('.');
        if (separator <= 0 || separator == normalizedIdentity.Length - 1 ||
            normalizedIdentity.Any(character => !char.IsLetterOrDigit(character) && character is not ('_' or '.' or '+')) ||
            !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(project))
            return indeterminate;

        try
        {
            var root = Path.GetFullPath(checkout);
            var projectFile = Path.GetFullPath(project, root);
            var relativeProject = Path.GetRelativePath(root, projectFile);
            var module = Path.Combine(root, "scripts", "MtpTestRunner.psm1");
            if (Path.IsPathRooted(relativeProject) || relativeProject.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !File.Exists(projectFile) || !File.Exists(module))
                return indeterminate;

            var projectDirectory = Path.GetDirectoryName(projectFile)!;
            var className = normalizedIdentity[..separator];
            var simpleName = className[(className.LastIndexOfAny(['.', '+']) + 1)..];
            var methodName = normalizedIdentity[(separator + 1)..];
            var inputs = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Module = module, ProjectDirectory = projectDirectory, Filter = $"FullyQualifiedName~{normalizedIdentity}",
                SimpleName = simpleName, MethodName = methodName
            }));
            var command = $$"""
                $ErrorActionPreference = 'Stop'
                [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $inputs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{inputs}}')) | ConvertFrom-Json
                Import-Module -Name $inputs.Module -Force -DisableNameChecking
                $testSource = @{ Directory = $inputs.ProjectDirectory; Index = $null }
                $arguments = @(ConvertTo-MtpFilterArguments -Filter $inputs.Filter -TestSource $testSource)
                $classKnown = $false
                $fallbackMayMatch = $true
                if ($null -ne $testSource.Index -and $arguments -notcontains '--filter-method') {
                    $sourcesByType = $testSource.Index.SourcesByType
                    $classKnown = $sourcesByType.ContainsKey($inputs.SimpleName)
                    # The fallback is a wildcard class filter. The last segment could appear in
                    # a type, namespace, or an ambiguous method declaration in the runner's index.
                    $fallbackMayMatch = $false
                    foreach ($source in $sourcesByType.Values) {
                        foreach ($text in $source) {
                            if ($text.IndexOf($inputs.MethodName, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                                $fallbackMayMatch = $true
                                break
                            }
                        }
                        if ($fallbackMayMatch) { break }
                    }
                }
                @{ Arguments = $arguments; ClassKnown = $classKnown; FallbackMayMatch = $fallbackMayMatch } | ConvertTo-Json -Compress
                """;
            var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            var result = AcceptanceProcessRunner.RunProcessAsync(
                [WorkerShell.Executable, "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encodedCommand],
                root, timeout, forceUtf8ConsoleOutput: false, CancellationToken.None, suppressDiagnosticCaptures: true)
                .GetAwaiter().GetResult();
            if (result.ExitCode != 0 || result.TimedOut || result.CaptureLimited || result.StandardOutput is not { } output)
                return indeterminate;

            var selection = JsonSerializer.Deserialize<SourceSelection>(output);
            if (selection?.Arguments is not { } arguments) return indeterminate;
            if (arguments is ["--filter-class", { Length: > 0 }, "--filter-method", { Length: > 0 }])
                return new(SoloRepairSelectionOutcome.Matched, arguments);
            if (arguments is ["--filter-class", var fallback] && fallback == $"*{normalizedIdentity}*" &&
                selection is { ClassKnown: true, FallbackMayMatch: false } &&
                !AdditionalCompileSourceMayMatch(root, projectFile, methodName))
                return new(SoloRepairSelectionOutcome.ZeroSelection, arguments);

            return new(SoloRepairSelectionOutcome.Indeterminate, arguments);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or Win32Exception or InvalidOperationException or JsonException or XmlException)
        {
            return indeterminate;
        }
    }

    private static bool AdditionalCompileSourceMayMatch(string checkout, string projectFile, string methodName)
    {
        // The runner indexes the project directory. Explicit Compile inputs can also bring in sources
        // outside that index. Unresolved paths or imports are sufficient to keep the verifier eligible.
        var projectDirectory = Path.GetDirectoryName(projectFile)!;
        if (BuildFileMayAddMatch(projectFile, optional: false)) return true;

        for (string? directory = projectDirectory; directory is not null && IsInsideCheckout(directory);
             directory = Path.GetDirectoryName(directory))
        {
            if (BuildFileMayAddMatch(Path.Combine(directory, "Directory.Build.props"), optional: true) ||
                BuildFileMayAddMatch(Path.Combine(directory, "Directory.Build.targets"), optional: true))
                return true;
        }

        return false;

        bool BuildFileMayAddMatch(string buildFile, bool optional)
        {
            XDocument document;
            try { document = XDocument.Load(buildFile); }
            catch (FileNotFoundException) when (optional) { return false; }

            if (document.Root?.Name.LocalName != "Project" ||
                document.Descendants().Any(element => element.Name.LocalName is
                    "Import" or "DirectoryBuildPropsPath" or "DirectoryBuildTargetsPath"))
                return true;

            var definingDirectory = Path.GetDirectoryName(buildFile)! + Path.DirectorySeparatorChar;
            foreach (var item in document.Descendants().Where(element =>
                         element.Name.LocalName.Equals("Compile", StringComparison.OrdinalIgnoreCase)))
            {
                if (item.Attribute("Include") is not { } include) continue;
                foreach (var entry in include.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var path = entry.Replace("$(MSBuildThisFileDirectory)", definingDirectory, StringComparison.OrdinalIgnoreCase)
                        .Replace('\\', '/');
                    if (path.IndexOfAny(['$', '@', '%', '*', '?']) >= 0) return true;
                    var fullPath = Path.GetFullPath(path, projectDirectory);
                    if (!IsInsideCheckout(fullPath)) return true;

                    // Escaped identifiers can hide the selector segment from a literal search.
                    var source = File.ReadAllText(fullPath);
                    if (source.Contains(methodName, StringComparison.OrdinalIgnoreCase) ||
                        source.Contains("\\u", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        bool IsInsideCheckout(string path)
        {
            var relative = Path.GetRelativePath(checkout, path);
            return relative != ".." && !Path.IsPathRooted(relative) &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    private sealed record SourceSelection(string[]? Arguments, bool? ClassKnown, bool? FallbackMayMatch);
}
