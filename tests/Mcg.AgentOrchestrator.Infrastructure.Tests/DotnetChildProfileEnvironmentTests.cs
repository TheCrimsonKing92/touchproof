using System.Reflection;
using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: tests own their dictionaries and only read the initialized process environment.
public sealed class DotnetChildProfileEnvironmentTests
{
    private const string PathGuard = "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_SetsSdkGuardsAndPreservesOtherEntries(bool existingEntries)
    {
        var environment = new Dictionary<string, string?>();
        if (existingEntries)
        {
            environment[PathGuard] = "1";
            environment["DOTNET_NOLOGO"] = "0";
            environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "true";
            environment["PATH"] = "original-path";
            environment["UNRELATED"] = null;
        }

        DotnetChildProfileEnvironment.Apply(environment);

        Assert.Equal("0", environment[PathGuard]);
        Assert.Equal("1", environment["DOTNET_NOLOGO"]);
        Assert.Equal("false", environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
        Assert.Equal(existingEntries ? 5 : 3, environment.Count);
        if (existingEntries)
        {
            Assert.Equal("original-path", environment["PATH"]);
            Assert.Null(environment["UNRELATED"]);
        }
    }

    [Fact]
    public void TestSupportModuleLoad_SetsTheProcessPathGuard()
    {
        var module = typeof(SharedTestSupport).Module;
        RuntimeHelpers.RunModuleConstructor(module.ModuleHandle);

        Assert.Equal("0", Environment.GetEnvironmentVariable(PathGuard));
        // A managed runner can supply the same value. Require TestSupport's initializer too.
        var initializerType = Assert.Single(module.GetTypes(), type => type.Name == "DotnetGlobalToolsPathGuardInitializer");
        Assert.Contains(initializerType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly),
            method => method.IsDefined(typeof(ModuleInitializerAttribute), inherit: false));
    }
}
