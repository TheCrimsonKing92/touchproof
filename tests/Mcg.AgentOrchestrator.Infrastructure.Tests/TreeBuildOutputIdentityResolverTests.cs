using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TreeBuildOutputIdentityResolverTests
{
    [Fact]
    public async Task ResolveAsync_PreservesAcceptanceVectorAndRelocatesOnlyTargetAndArtifacts()
    {
        var root = Directory.CreateTempSubdirectory("tree-output-identity-");
        try
        {
            var project = Path.Combine(root.FullName, "app.csproj");
            File.WriteAllText(project, "<Project />");
            string[] arguments = ["dotnet", "build", "app.csproj", "--verbosity", "minimal", "-c", "Release",
                "-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false"];
            var first = await Resolve("worker");
            var second = await Resolve("acceptance");

            Assert.NotNull(first);
            Assert.NotNull(second);
            var expected = new TreeBuildOutputIdentity(
                ["dotnet", "build", project, "--verbosity", "minimal", "-c", "Release",
                 "-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false", "--artifacts-path", "<artifacts>",
                 "-maxcpucount:2", "-p:BuildInParallel=false"],
                "Release", "10.0.100", RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString());
            Assert.Equal(expected.BuildArguments, first.BuildArguments);
            Assert.Equal(TreeBuildOutputStore.IdentityKey(expected), TreeBuildOutputStore.IdentityKey(first));
            Assert.Equal(TreeBuildOutputStore.IdentityKey(first), TreeBuildOutputStore.IdentityKey(second));
            Assert.Equal("app.csproj", arguments[2]);

            Task<TreeBuildOutputIdentity?> Resolve(string slot)
            {
                var artifacts = Path.Combine(root.FullName, slot);
                var environment = new DotnetBuildEnvironment(slot, root.FullName, artifacts, Path.Combine(root.FullName, "lock"),
                    ["--artifacts-path", artifacts, "-maxcpucount:2", "-p:BuildInParallel=false"], slot);
                return TreeBuildOutputIdentityResolver.ResolveAsync(arguments, environment, root.FullName, null,
                    CancellationToken.None, (command, _) =>
                    {
                        Assert.Equal(new[] { "msbuild", project, "-p:Configuration=Release", "-p:RunAnalyzers=false",
                            "-p:EnforceCodeStyleInBuild=false", $"-p:ArtifactsPath={artifacts}", "-p:BuildInParallel=false",
                            "-getProperty:Configuration,NETCoreSdkVersion", "-nologo" }, command);
                        return Task.FromResult<string?>("""{"Properties":{"Configuration":"Release","NETCoreSdkVersion":"10.0.100"}}""");
                    });
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
