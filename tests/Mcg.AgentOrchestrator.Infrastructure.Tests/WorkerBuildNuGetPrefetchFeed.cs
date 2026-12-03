using System.IO.Compression;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WorkerBuildNuGetPrefetchFeed : IDisposable
{
    internal const string Version = "1.0.0";
    internal string Root { get; } = Directory.CreateTempSubdirectory("mcg-nuget-prefetch-test-").FullName;
    internal string Id { get; } = "Mcg.PrefetchFixture.P" + Guid.NewGuid().ToString("N");
    internal string Folder => Path.Combine(Root, "feed");
    internal string PackageDirectory { get; }
    internal string PackageVersionDirectory => Path.Combine(PackageDirectory, Version);

    internal WorkerBuildNuGetPrefetchFeed()
    {
        var variable = AcceptanceTempRootNames.NuGetPackagesVariable;
        var packages = AcceptanceTempRootNames.ResolveNuGetPackagesFolder(Environment.GetEnvironmentVariable(variable));
        PackageDirectory = Path.Combine(Path.GetFullPath(packages), Id.ToLowerInvariant());
        Directory.CreateDirectory(Folder);
    }

    internal void AddPackage()
    {
        using var archive = ZipFile.Open(Path.Combine(Folder, $"{Id}.{Version}.nupkg"), ZipArchiveMode.Create);
        using (var stream = archive.CreateEntry($"{Id}.nuspec").Open())
            new XElement("package", new XElement("metadata",
                new XElement("id", Id), new XElement("version", Version),
                new XElement("authors", "Fixture"), new XElement("description", "Worker build prefetch fixture")))
                .Save(stream);
        archive.CreateEntry("lib/net10.0/_._");
    }

    internal void WriteProject(string path)
    {
        new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("NuGetAudit", "false")),
            new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", Id),
                new XAttribute("Version", $"[{Version}]")))).Save(path);
    }

    public void Dispose()
    {
        try { SharedTestSupport.RemoveTempDirectory(PackageDirectory); }
        finally { SharedTestSupport.RemoveTempDirectory(Root); }
    }
}
