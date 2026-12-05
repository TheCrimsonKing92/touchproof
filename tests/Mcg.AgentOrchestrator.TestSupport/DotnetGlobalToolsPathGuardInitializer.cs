using System.Runtime.CompilerServices;

internal static class DotnetGlobalToolsPathGuardInitializer
{
#pragma warning disable CA2255 // TestSupport establishes the guard when its module loads.
    [ModuleInitializer]
    internal static void Initialize() =>
        Environment.SetEnvironmentVariable("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "0");
#pragma warning restore CA2255
}
