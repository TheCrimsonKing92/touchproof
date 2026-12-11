namespace Mcg.AgentOrchestrator.Infrastructure;

public static class BuildAnalyzerArguments
{
    // The launch scripts read these single-line declarations before any assemblies are built.
    public static IReadOnlyList<string> Off { get; } = Array.AsReadOnly<string>(["-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false"]);
    public static IReadOnlyList<string> On { get; } = Array.AsReadOnly<string>(["-p:RunAnalyzers=true", "-p:EnforceCodeStyleInBuild=true"]);
}
