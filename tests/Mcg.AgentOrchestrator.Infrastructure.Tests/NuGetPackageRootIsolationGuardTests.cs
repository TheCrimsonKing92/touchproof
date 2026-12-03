using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

// Parallel-safe: reads repository files and uses a unique temp root and child-only environment.
public sealed class NuGetPackageRootIsolationGuardTests(ITestOutputHelper output) : IDisposable
{
    private const string ToolDirectory = "tools/Mcg.ConductorHeapOwnerReport";
    private const string RootProps = "Directory.Build.props";
    private const string PackageRootNames = "RestorePackagesPath|NuGetPackageRoot";
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly Regex ArtifactsPathReference =
        new(@"\$\(ArtifactsPath\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex XmlComment =
        new(@"<!--.*?(?:-->|\z)", RegexOptions.Singleline);
    private static readonly Regex PackageRootAssignment =
        new($@"<(?<name>(?:[\w.-]+:)?(?:{PackageRootNames}))\b[^<>]*>(?<value>[^<]*)</\k<name>\s*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private string? _tempRoot;

    [Fact]
    public void HeapOwnerReportProps_ImportsOnlyRootProps()
    {
        var root = VerifiedRepositoryRoot.Find();
        var propsPath = Path.Combine(root, ToolDirectory, RootProps);
        var project = XDocument.Load(propsPath).Root!;

        Assert.Equal("Project", project.Name.LocalName);
        var import = Assert.Single(project.Elements());
        Assert.Equal("Import", import.Name.LocalName);
        Assert.Empty(import.Elements());
        var importedPath = Assert.Single(import.Attributes());
        Assert.Equal("Project", importedPath.Name.LocalName);
        Assert.Equal(Path.Combine(root, RootProps),
            Path.GetFullPath(importedPath.Value, Path.GetDirectoryName(propsPath)!),
            ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public void TrackedMsBuildFiles_DoNotRootPackagesUnderIsolatedArtifacts()
    {
        var root = VerifiedRepositoryRoot.Find();
        var files = ListTrackedMsBuildFiles(root);
        Assert.Contains(RootProps, files);
        Assert.Contains($"{ToolDirectory}/{RootProps}", files);

        var offenders = files.SelectMany(path => FindOffenders(path, File.ReadAllText(Path.Combine(root, path))))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"NuGet package roots under isolated artifacts were assigned at:\n{string.Join('\n', offenders)}");
    }

    [Theory]
    [InlineData("<Project>\n<PropertyGroup><RestorePackagesPath>$(McgIsolatedArtifactsPath)/../p</RestorePackagesPath></PropertyGroup>\n</Project>", 2)]
    [InlineData("<Project>\n<PropertyGroup><RestorePackagesPath>$(ArtifactsPath)/x</RestorePackagesPath></PropertyGroup>\n</Project>", 2)]
    [InlineData("<Project>\n<PropertyGroup><RestorePackagesPath>$(ArtifactsPath)/x/./../p</RestorePackagesPath></PropertyGroup>\n</Project>", 2)]
    [InlineData("<Project><PropertyGroup><RestorePackagesPath>$(ArtifactsPath)/../packages</RestorePackagesPath></PropertyGroup></Project>", 0)]
    [InlineData(@"<Project><PropertyGroup><NuGetPackageRoot>$(artifactspath)\.\..\p</NuGetPackageRoot></PropertyGroup></Project>", 0)]
    [InlineData("<Project>\n<Target Name=\"Configure\"><PropertyGroup>\n<NuGetPackageRoot Condition=\"'$(Flag)' == 'true'\">$(ArtifactsPath)/packages</NuGetPackageRoot>\n</PropertyGroup></Target>\n</Project>", 3)]
    [InlineData("<Project><!-- <NuGetPackageRoot>$(McgIsolatedArtifactsPath)/p</NuGetPackageRoot> --></Project>", 0)]
    [InlineData("<Project><ItemGroup><Example Include=\"file\"><NuGetPackageRoot>$(ArtifactsPath)/p</NuGetPackageRoot></Example></ItemGroup></Project>", 0)]
    [InlineData("<Project><PropertyGroup><RestorePackagesPath Condition=\"'$(ArtifactsPath)' != ''\">$(MSBuildThisFileDirectory)artifacts/packages</RestorePackagesPath></PropertyGroup></Project>", 0)]
    [InlineData("<Project><!--\n<RestorePackagesPath>$(ArtifactsPath)/ignored</RestorePackagesPath>\n-->\n<NuGetPackageRoot>\n$(ArtifactsPath)/p\n</NuGetPackageRoot>", 4)]
    public void Detector_ClassifiesPackageRootValues(string xml, int offendingLine)
    {
        const string path = "tools/Fixture/Example.targets";
        var offenders = FindOffenders(path, xml);

        if (offendingLine == 0)
            Assert.Empty(offenders);
        else
            Assert.StartsWith($"{path}:{offendingLine}: ", Assert.Single(offenders), StringComparison.Ordinal);
    }

    [Fact]
    public void HeapOwnerReportProject_ResolvesNuGetPackageRootFromNuGetPackages()
    {
        var root = VerifiedRepositoryRoot.Find();
        _tempRoot = CreateTempDirectory();
        var isolated = Path.Combine(_tempRoot, "isolated");
        var sharedPackages = Path.Combine(_tempRoot, "shared-packages");
        var project = Path.Combine(root, ToolDirectory, "src", "Mcg.ConductorHeapOwnerReport.csproj");
        var start = new ProcessStartInfo(ResolveDotnetHostPath())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "msbuild", project, "-nologo", "-noAutoResponse",
                $"-p:McgIsolatedArtifactsPath={isolated}", "-getProperty:NuGetPackageRoot"
            }
        };
        KeepPlatformEnvironment(start);
        start.Environment["NUGET_PACKAGES"] = sharedPackages;
        start.Environment["DOTNET_CLI_HOME"] = _tempRoot;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        var result = TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromMinutes(1));
        output.WriteLine($"NuGetPackageRoot evaluation in '{project}' exited {result.ExitCode}.\n{result.Stdout}\n{result.Stderr}");
        Assert.True(result.ExitCode == 0,
            $"NuGetPackageRoot evaluation in '{project}' exited {result.ExitCode}.\n{result.Stdout}\n{result.Stderr}");

        var evaluated = result.Stdout.Trim().Replace('\\', Path.DirectorySeparatorChar);
        Assert.True(Path.IsPathFullyQualified(evaluated), $"MSBuild returned '{evaluated}' for NuGetPackageRoot.");
        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evaluated));
        Assert.Equal(sharedPackages, resolved, ignoreCase: OperatingSystem.IsWindows());

        var relative = Path.GetRelativePath(isolated, resolved);
        Assert.True(Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", PathComparison),
            $"NuGetPackageRoot '{resolved}' is within McgIsolatedArtifactsPath '{isolated}'.");
    }

    private static string[] ListTrackedMsBuildFiles(string root)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "git.exe" : "git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-c", "core.fsmonitor=false", "ls-files", "-z", "--cached" }
        };
        KeepPlatformEnvironment(start);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        var result = TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromMinutes(1));
        var invocation = $"git -c core.fsmonitor=false ls-files -z --cached in '{root}'";
        Assert.True(result.ExitCode == 0, $"{invocation} exited {result.ExitCode}.\n{result.Stderr}");
        Assert.True(result.Stdout.EndsWith('\0'), $"{invocation} did not return a complete tracked-file inventory.");

        return result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Where(IsMsBuildFile)
            .ToArray();
    }

    private static void KeepPlatformEnvironment(ProcessStartInfo start)
    {
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "PATHEXT", "SystemRoot", "WINDIR", "COMSPEC", "TEMP", "TMP", "TMPDIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        }
    }

    private static bool IsMsBuildFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".targets", StringComparison.OrdinalIgnoreCase) ||
            extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] FindOffenders(string path, string xml)
    {
        try
        {
            return XDocument.Parse(xml, LoadOptions.SetLineInfo).Descendants()
                .Where(element => element.Parent?.Name.LocalName == "PropertyGroup" &&
                    IsPackageRootProperty(element.Name.LocalName) && UsesIsolatedArtifacts(element.Value))
                .Select(element => $"{path}:{((IXmlLineInfo)element).LineNumber}: {element.Name.LocalName} = {element.Value.Trim()}")
                .ToArray();
        }
        catch (XmlException)
        {
            // Preserve source line numbers when ignoring comments in malformed fixtures.
            var text = XmlComment.Replace(xml.ReplaceLineEndings("\n"),
                comment => new string('\n', comment.Value.AsSpan().Count('\n')));
            return PackageRootAssignment.Matches(text)
                .Where(match => UsesIsolatedArtifacts(match.Groups["value"].Value))
                .Select(match => $"{path}:{text.AsSpan(0, match.Index).Count('\n') + 1}: " +
                    $"{match.Groups["name"].Value} = {match.Groups["value"].Value.Trim()}")
                .ToArray();
        }
    }

    private static bool IsPackageRootProperty(string name) =>
        name.Equals("RestorePackagesPath", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("NuGetPackageRoot", StringComparison.OrdinalIgnoreCase);

    private static bool UsesIsolatedArtifacts(string value) =>
        value.Contains("$(McgIsolatedArtifactsPath)", StringComparison.OrdinalIgnoreCase) ||
        ArtifactsPathReference.Split(value).Skip(1).Any(suffix => !StepsAboveArtifacts(suffix));

    private static bool StepsAboveArtifacts(string suffix)
    {
        var childDepth = 0;
        foreach (var segment in suffix.Trim().Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            switch (segment)
            {
                case ".":
                    break;
                case ".." when childDepth == 0:
                    return true;
                case "..":
                    childDepth--;
                    break;
                default:
                    childDepth++;
                    break;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_tempRoot is not null)
            Directory.Delete(_tempRoot, recursive: true);
    }
}
