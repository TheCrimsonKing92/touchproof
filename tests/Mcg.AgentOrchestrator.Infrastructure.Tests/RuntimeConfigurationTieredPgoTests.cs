using Xunit;

// Parallel-safe: only reads the App runtimeconfig copied by this project's App reference.
public sealed class RuntimeConfigurationTieredPgoTests
{
    private const string AppProject = "Mcg.AgentOrchestrator.App";

    [Fact]
    public void AppRuntimeConfig_DisablesTieredPgo() =>
        TieredPgoRuntimeConfigurationTests.AssertFalseProperties(
            AppProject, TieredPgoRuntimeConfigurationTests.TieredPgoProperty);

    [Fact]
    public void AppRuntimeConfig_ExistingGcSettings_AreUnchanged() =>
        TieredPgoRuntimeConfigurationTests.AssertFalseProperties(
            AppProject, "System.GC.Server", "System.GC.Concurrent");
}
