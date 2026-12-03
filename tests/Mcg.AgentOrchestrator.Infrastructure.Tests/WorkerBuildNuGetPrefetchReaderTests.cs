using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its declaration files.
public sealed class WorkerBuildNuGetPrefetchReaderTests
{
    [Fact]
    public void Read_CollectsCentrallyVersionedReferencesDownloadsAndFrameworks()
    {
        var root = Directory.CreateTempSubdirectory("mcg-nuget-prefetch-reader-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), """
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                  <ItemGroup><PackageVersion Include="Central.Library"><Version>2.3.4</Version></PackageVersion></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"), """
                <Project><PropertyGroup><TargetFrameworks>net8.0; net10.0</TargetFrameworks></PropertyGroup></Project>
                """);
            File.WriteAllText(Path.Combine(root, "candidate.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="Central.Library" />
                    <PackageDownload Include="Download.Library" Version="[3.0.0];[4.0.0]" />
                    <PackageReference Include="Unresolved.Library" Version="$(SomeVersion)" />
                  </ItemGroup>
                </Project>
                """);

            var declarations = WorkerBuildNuGetPrefetch.Read(root, ["candidate.csproj"]);

            Assert.Equal(new[] { "net10.0", "net8.0" }, declarations.Frameworks.Order(StringComparer.Ordinal));
            Assert.Equal(4, declarations.Packages.Count);
            foreach (var framework in declarations.Frameworks)
            {
                Assert.Contains(new WorkerBuildNuGetPrefetch.Package("Central.Library", "2.3.4", framework, false), declarations.Packages);
                Assert.Contains(new WorkerBuildNuGetPrefetch.Package("Download.Library", "[3.0.0];[4.0.0]", framework, true), declarations.Packages);
            }
            Assert.Equal("worker_build_prefetch_skipped=Unresolved.Library; reason=unresolvable-version; file=candidate.csproj",
                Assert.Single(declarations.Diagnostics));
            Assert.DoesNotContain(declarations.Packages, package => package.Id == "Unresolved.Library");
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }
}
