using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class WorkerBuildNuGetPrefetch(IReadOnlyList<string>? hostSources = null)
{
    internal const string RestoreOutputLog = "nuget-prefetch.out.log";
    internal const string RestoreErrorLog = "nuget-prefetch.err.log";
    internal const string ReaderLog = "nuget-prefetch.declarations.log";
    private static readonly Regex PackageId = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z");
    private static readonly Regex Framework = new(@"\A[A-Za-z0-9][A-Za-z0-9.-]*\z");
    // Limit what crosses from candidate XML into MSBuild project values. In particular,
    // percent escapes and property, item and metadata expressions must never reach MSBuild.
    private static readonly Regex VersionText = new(@"\A[0-9A-Za-z.*+,\[\]() -]+\z");
    private static readonly Regex ExactVersion = new(@"\A[0-9][0-9A-Za-z.+-]*\z");
    private readonly string[]? _hostSources = hostSources?.ToArray();

    internal sealed record Package(string Id, string Version, string Framework, bool Download);
    internal sealed record ProjectPackages(string Path, IReadOnlyList<string> Frameworks, IReadOnlyList<Package> Packages);
    internal sealed record Declaration(IReadOnlyList<Package> Packages, IReadOnlyList<string> Frameworks,
        IReadOnlyList<string> Diagnostics, IReadOnlyList<ProjectPackages> Projects);
    internal sealed record Result(bool Restored, string? Failure = null);

    internal static Declaration Read(string root, IReadOnlyList<string> projects, CancellationToken token = default)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var pending = new Queue<string>(projects);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var documents = new Dictionary<string, XDocument?>(StringComparer.OrdinalIgnoreCase);
        var packages = new HashSet<Package>();
        var frameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new HashSet<string>(StringComparer.Ordinal);
        var declarations = new List<ProjectPackages>();
        while (pending.TryDequeue(out var candidate))
        {
            token.ThrowIfCancellationRequested();
            if (PathInWorktree(root, candidate) is not { } project || !visited.Add(project)) continue;

            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var elements = new List<(XElement Element, string File)>();
            var projectDirectory = Path.GetDirectoryName(project)!;
            foreach (var name in new[] { "Directory.Build.props", "Directory.Packages.props" })
                if (Nearest(projectDirectory, name) is { } props) Collect(props);
            Collect(project);
            if (Nearest(projectDirectory, "Directory.Build.targets") is { } targets) Collect(targets);

            var projectFrameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (element, file) in elements)
            {
                var kind = element.Name.LocalName;
                if (kind is "TargetFramework" or "TargetFrameworks")
                {
                    if (IsConditional(element))
                    {
                        Skip(kind, "conditional", file);
                        continue;
                    }
                    foreach (var framework in SplitList(element.Value))
                    {
                        if (Framework.IsMatch(framework)) projectFrameworks.Add(framework);
                        else Skip(kind, "unresolvable-framework", file);
                    }
                }
                else if (kind == "PackageVersion")
                {
                    var id = Attribute(element, "Include") ?? Attribute(element, "Update");
                    if (LiteralPackage(id, element, file) &&
                        ResolveVersion(id!, Metadata(element, "Version"), download: false, file) is { } version)
                        centralVersions[id!] = version;
                }
                else if (kind == "ProjectReference" && !IsConditional(element) &&
                    ResolveRelative(file, Attribute(element, "Include")) is { } reference &&
                    Path.GetExtension(reference).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                    pending.Enqueue(reference);
            }
            frameworks.UnionWith(projectFrameworks);

            var projectPackages = new HashSet<Package>();
            foreach (var (element, file) in elements)
            {
                var kind = element.Name.LocalName;
                if (kind is not ("PackageReference" or "PackageDownload")) continue;
                var id = Attribute(element, "Include");
                if (!LiteralPackage(id, element, file)) continue;
                var download = kind == "PackageDownload";
                var version = download ? Metadata(element, "Version")
                    : Metadata(element, "VersionOverride") ?? Metadata(element, "Version") ?? centralVersions.GetValueOrDefault(id!);
                if (ResolveVersion(id!, version, download, file) is not { } literal) continue;
                if (projectFrameworks.Count == 0) Skip(id!, "missing-framework", file);
                foreach (var framework in projectFrameworks)
                    projectPackages.Add(new(id!, literal, framework, download));
            }
            if (projectPackages.Count > 0)
            {
                packages.UnionWith(projectPackages);
                declarations.Add(new(project, projectFrameworks.ToArray(), projectPackages.ToArray()));
            }

            void Collect(string file)
            {
                token.ThrowIfCancellationRequested();
                if (!files.Add(file)) return;
                if (!documents.TryGetValue(file, out var document))
                {
                    try
                    {
                        using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                        document = XDocument.Load(reader);
                    }
                    catch (XmlException) { Skip("file", "malformed-xml", file); }
                    documents[file] = document;
                }
                if (document?.Root is not { } projectElement || projectElement.Name.LocalName != "Project") return;
                foreach (var element in projectElement.Descendants())
                {
                    var kind = element.Name.LocalName;
                    if (kind == "Import" && !IsConditional(element) &&
                        ResolveRelative(file, Attribute(element, "Project")) is { } import)
                    {
                        var extension = Path.GetExtension(import);
                        if (extension.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                            extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)) Collect(import);
                    }
                    else if (element.Parent?.Name.LocalName == "ItemGroup" &&
                        kind is "PackageVersion" or "PackageReference" or "PackageDownload" or "ProjectReference")
                        elements.Add((element, file));
                    else if (element.Parent?.Name.LocalName == "PropertyGroup" &&
                        kind is "TargetFramework" or "TargetFrameworks")
                        elements.Add((element, file));
                }
            }
        }
        return new(packages.ToArray(), frameworks.ToArray(), diagnostics.ToArray(), declarations);

        string? Nearest(string directory, string name)
        {
            for (var current = new DirectoryInfo(directory); current is not null && IsWithin(root, current.FullName);
                current = current.Parent)
                if (PathInWorktree(root, Path.Combine(current.FullName, name)) is { } path) return path;
            return null;
        }

        string? ResolveRelative(string file, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) ||
                value.IndexOfAny(['$', '@', '%', '*', '?', ';', ':']) >= 0) return null;
            return PathInWorktree(root, Path.Combine(Path.GetDirectoryName(file)!, value));
        }

        bool LiteralPackage(string? id, XElement element, string file)
        {
            if (id is null) return false;
            if (IsConditional(element)) { Skip(id, "conditional", file); return false; }
            if (PackageId.IsMatch(id)) return true;
            Skip(id, "unresolvable-id", file);
            return false;
        }

        string? ResolveVersion(string id, string? version, bool download, string file)
        {
            if (string.IsNullOrWhiteSpace(version)) { Skip(id, "missing-version", file); return null; }
            if (download)
            {
                var versions = SplitList(version);
                if (versions.Length != 0 && versions.All(v => v.StartsWith('[') && v.EndsWith(']') &&
                    ExactVersion.IsMatch(v[1..^1].Trim())))
                    return string.Join(';', versions);
            }
            else if (VersionText.IsMatch(version)) return version;
            Skip(id, "unresolvable-version", file);
            return null;
        }

        void Skip(string name, string reason, string file) => diagnostics.Add(
            $"worker_build_prefetch_skipped={name}; reason={reason}; file={Path.GetRelativePath(root, file)}");
    }

    internal Result Run(string root, IReadOnlyList<string> projects, string artifactsPath, string logDirectory,
        CancellationToken token, Action? checkCurrent = null)
    {
        var stage = "read";
        string? currentProject = null;
        try
        {
            var declaration = Read(root, projects, token);
            var diagnostics = declaration.Diagnostics.ToList();
            var generatedProjects = new List<(string RelativePath, XElement Project)>();
            foreach (var project in declaration.Projects)
            {
                var relativePath = Path.GetRelativePath(root, project.Path);
                generatedProjects.Add((relativePath, CreateProject(project, relativePath, diagnostics)));
            }
            if (diagnostics.Count > 0) File.WriteAllLines(Path.Combine(logDirectory, ReaderLog), diagnostics);
            if (generatedProjects.Count == 0) return new(false);

            stage = "config";
            var userConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NuGet", "NuGet.Config");
            if (_hostSources is null && (!File.Exists(userConfig) || InsideCandidate(userConfig)))
                return Failed("Host user NuGet configuration is unavailable.");

            stage = "write";
            var scratch = Path.Combine(OrchestratorTempRoot.GetRoot(), $"mcg-nuget-prefetch-{Guid.NewGuid():N}");
            if (InsideCandidate(scratch))
                return Failed("Host temporary directory must be outside the worktree and build artifacts.");
            Directory.CreateDirectory(scratch);
            try
            {
                var config = _hostSources is null ? userConfig : WriteHostConfig(scratch, _hostSources);
                using var outputLog = File.CreateText(Path.Combine(logDirectory, RestoreOutputLog));
                using var errorLog = File.CreateText(Path.Combine(logDirectory, RestoreErrorLog));
                for (var index = 0; index < generatedProjects.Count; index++)
                {
                    var (relativePath, project) = generatedProjects[index];
                    currentProject = relativePath;
                    stage = "write";
                    var projectScratch = Directory.CreateDirectory(Path.Combine(scratch, $"project-{index}")).FullName;
                    var projectPath = Path.Combine(projectScratch, "prefetch.csproj");
                    project.Save(projectPath);
                    var info = RestoreStartInfo(projectScratch, projectPath, config);
                    var output = Path.Combine(projectScratch, RestoreOutputLog);
                    var error = Path.Combine(projectScratch, RestoreErrorLog);
                    int? exit;
                    try
                    {
                        exit = Restore(info, output, error);
                    }
                    finally
                    {
                        AppendCapture(outputLog, output, relativePath);
                        AppendCapture(errorLog, error, relativePath);
                    }
                    token.ThrowIfCancellationRequested();
                    if (exit != 0)
                    {
                        var detail = string.Join(" | ", new[] { output, error }.SelectMany(File.ReadLines)
                            .Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(4));
                        return Failed($"exit={exit?.ToString() ?? "unobserved"}; {detail}");
                    }
                }
                currentProject = null;
                return new(true);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return Failed(error.Message);
        }

        int? Restore(ProcessStartInfo info, string output, string error)
        {
            token.ThrowIfCancellationRequested();
            checkCurrent?.Invoke();
            stage = "launch";
            using var child = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(info, output, error);
            try
            {
                child.Resume();
                stage = "restore";
                while (!child.WaitForOwnedExit(TimeSpan.FromMilliseconds(100)))
                {
                    token.ThrowIfCancellationRequested();
                    checkCurrent?.Invoke();
                }
                return child.TryReadOwnedExitCode();
            }
            finally
            {
                if (!child.Group.TerminateAndConfirmEmpty(TimeSpan.FromSeconds(10)))
                    throw new InvalidOperationException("Owned NuGet prefetch descendants did not become terminal.");
            }
        }

        bool InsideCandidate(string path) => IsWithin(root, path) || IsWithin(artifactsPath, path);
        Result Failed(string detail)
        {
            if (currentProject is not null) detail = $"project={currentProject}; {detail}";
            return new(false, $"worker_build_prefetch=failed; stage={stage}; {detail[..Math.Min(2048, detail.Length)]}");
        }
    }

    private static void AppendCapture(StreamWriter log, string capture, string relativePath)
    {
        if (!File.Exists(capture)) return;
        log.WriteLine($"project={relativePath}");
        foreach (var line in File.ReadLines(capture)) log.WriteLine(line);
        log.Flush();
    }

    private static XElement CreateProject(ProjectPackages declaration, string relativePath, List<string> diagnostics)
    {
        var groups = declaration.Packages.GroupBy(package => package.Framework, StringComparer.OrdinalIgnoreCase);
        var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFrameworks", string.Join(';', declaration.Frameworks))));
        foreach (var framework in groups)
        {
            var items = new XElement("ItemGroup", new XAttribute("Condition", $"'$(TargetFramework)' == '{framework.Key}'"));
            foreach (var package in framework.GroupBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
            {
                var references = package.Where(item => !item.Download).Select(item => item.Version).Distinct().ToArray();
                if (references.Length > 0)
                    items.Add(PackageItem("PackageReference", package.Key, references[0]));
                var downloads = package.Where(item => item.Download).SelectMany(item => SplitList(item.Version)).ToList();
                foreach (var version in references.Skip(1))
                {
                    if (ExactVersion.IsMatch(version)) downloads.Add($"[{version}]");
                    else if (version.StartsWith('[') && version.EndsWith(']') && ExactVersion.IsMatch(version[1..^1].Trim()))
                        downloads.Add(version);
                    else diagnostics.Add($"worker_build_prefetch_skipped={package.Key}; reason=conflicting-version; framework={framework.Key}; version={version}; project={relativePath}");
                }
                if (downloads.Count > 0)
                    items.Add(PackageItem("PackageDownload", package.Key, string.Join(';', downloads.Distinct())));
            }
            project.Add(items);
        }
        return project;
    }

    private static XElement PackageItem(string kind, string id, string version) =>
        new(kind, new XAttribute("Include", id), new XAttribute("Version", version));

    private static string WriteHostConfig(string scratch, IReadOnlyList<string> sources)
    {
        var path = Path.Combine(scratch, "NuGet.Config");
        new XElement("configuration", new XElement("packageSources", new XElement("clear"),
            sources.Select((value, index) => new XElement("add", new XAttribute("key", $"host{index}"),
                new XAttribute("value", value))))).Save(path);
        return path;
    }

    private static ProcessStartInfo RestoreStartInfo(string scratch, string project, string config)
    {
        var executable = Environment.ProcessPath;
        if (executable is null || !Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = scratch };
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "PATH", "PATHEXT", "USERPROFILE", "LOCALAPPDATA",
            "APPDATA", "ProgramFiles", "ProgramFiles(x86)", "DOTNET_ROOT", "SSL_CERT_FILE" })
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        DotnetChildProfileEnvironment.Apply(info.Environment);
        var packagesVariable = AcceptanceTempRootNames.NuGetPackagesVariable;
        info.Environment[packagesVariable] = AcceptanceTempRootNames.ResolveNuGetPackagesFolder(Environment.GetEnvironmentVariable(packagesVariable));
        info.Environment["TEMP"] = scratch;
        info.Environment["TMP"] = scratch;
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var argument in new[] { "restore", project, "--configfile", config, "--verbosity", "normal",
            "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
            "-p:ImportDirectoryPackagesProps=false", "-p:ManagePackageVersionsCentrally=false", "-p:NuGetAudit=false" })
            info.ArgumentList.Add(argument);
        return info;
    }

    private static string? PathInWorktree(string root, string candidate)
    {
        var full = Path.GetFullPath(candidate, root);
        if (!IsWithin(root, full)) return null;
        var current = root;
        foreach (var segment in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((!File.Exists(current) && !Directory.Exists(current)) ||
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
        }
        return File.Exists(full) ? full : null;
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsConditional(XElement element) => element.AncestorsAndSelf().Any(ancestor =>
        ancestor.Attribute("Condition") is not null || ancestor.Name.LocalName is "Choose" or "Target");

    private static string? Attribute(XElement element, string name) => element.Attribute(name)?.Value.Trim();

    private static string? Metadata(XElement element, string name) => Attribute(element, name) ??
        element.Elements().FirstOrDefault(child => child.Name.LocalName == name && !IsConditional(child))?.Value.Trim();

    private static string[] SplitList(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
