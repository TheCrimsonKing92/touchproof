internal static class DiscoveryExitHandlerPolicy
{
    internal static bool ShouldRegisterExitWork(IReadOnlyList<string> args) =>
        !AssemblyTempRedirect.IsDiscoveryOnlyInvocation(args);
}
