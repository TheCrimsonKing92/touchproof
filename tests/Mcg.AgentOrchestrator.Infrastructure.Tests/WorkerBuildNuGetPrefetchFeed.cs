using System.IO.Compression;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WorkerBuildNuGetPrefetchFeed : IDisposable
{
    internal const string Version = "1.0.0";
    private readonly string _packagesRoot;
    private readonly HashSet<string> _cachePackageDirectories = new(StringComparer.OrdinalIgnoreCase);

    internal string Root { get; } = Directory.CreateTempSubdirectory("mcg-nuget-prefetch-test-").FullName;
    internal string Id { get; } = NewPackageId();
    internal string Folder => Path.Combine(Root, "feed");
    internal string PackageDirectory => CachePackageDirectory(Id);
    internal string PackageVersionDirectory => CacheVersionDirectory(Id, Version);

    internal WorkerBuildNuGetPrefetchFeed()
    {
        var variable = AcceptanceTempRootNames.NuGetPackagesVariable;
        var packages = AcceptanceTempRootNames.ResolveNuGetPackagesFolder(Environment.GetEnvironmentVariable(variable));
        _packagesRoot = Path.GetFullPath(packages);
        _cachePackageDirectories.Add(PackageDirectory);
        Directory.CreateDirectory(Folder);
    }

    internal static string NewPackageId() => "Mcg.PrefetchFixture.P" + Guid.NewGuid().ToString("N");

    private string CachePackageDirectory(string id) => Path.Combine(_packagesRoot, id.ToLowerInvariant());

    internal string CacheVersionDirectory(string id, string version) => Path.Combine(CachePackageDirectory(id), version);

    internal void AddPackage() => AddPackage(Id, Version);

    internal void AddPackage(string id, string version, params (string Id, string Version)[] dependencies)
    {
        _cachePackageDirectories.Add(CachePackageDirectory(id));
        var metadata = new XElement("metadata",
            new XElement("id", id), new XElement("version", version),
            new XElement("authors", "Fixture"), new XElement("description", "Worker build prefetch fixture"));
        if (dependencies.Length > 0)
            metadata.Add(new XElement("dependencies",
                new XElement("group", new XAttribute("targetFramework", "net10.0"),
                    dependencies.Select(dependency => new XElement("dependency",
                        new XAttribute("id", dependency.Id), new XAttribute("version", dependency.Version))))));
        using var archive = ZipFile.Open(Path.Combine(Folder, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
        using (var stream = archive.CreateEntry($"{id}.nuspec").Open())
            new XElement("package", metadata).Save(stream);
        archive.CreateEntry("lib/net10.0/_._");
    }

    internal void WriteProject(string path) => WriteProject(path, Id, Version);

    internal static void WriteProject(string path, string id, string version)
    {
        new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("NuGetAudit", "false")),
            new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", id),
                new XAttribute("Version", $"[{version}]")))).Save(path);
    }

    public void Dispose()
    {
        try
        {
            foreach (var directory in _cachePackageDirectories) SharedTestSupport.RemoveTempDirectory(directory);
        }
        finally { SharedTestSupport.RemoveTempDirectory(Root); }
    }
}
