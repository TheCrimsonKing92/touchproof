internal static class WorkerBuildMinimalProjectDefinition
{
    internal const string ProjectText = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    internal const string RepositoryPropertiesText = """
        <Project>
          <PropertyGroup>
            <RestoreConfigFile>$(MSBuildThisFileDirectory)NuGet.Config</RestoreConfigFile>
          </PropertyGroup>
        </Project>
        """;

    internal static void Write(string repositoryRoot)
    {
        File.WriteAllText(Path.Combine(repositoryRoot, WorkerBuildRequestFixture.Project), ProjectText);
        File.WriteAllText(Path.Combine(repositoryRoot, WorkerBuildRequestFixture.OtherProject), ProjectText);
        File.WriteAllText(Path.Combine(repositoryRoot, "Directory.Build.props"), RepositoryPropertiesText);
    }
}
