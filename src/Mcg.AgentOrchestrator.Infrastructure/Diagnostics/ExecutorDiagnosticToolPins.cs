using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record ExecutorDiagnosticToolPin(string PackageId, string Version)
{
    internal string ExecutableName => PackageId;
}

internal static class ExecutorDiagnosticToolPins
{
    internal static ExecutorDiagnosticToolPin Stack { get; } = new("dotnet-stack", "10.0.750501");
    internal static ExecutorDiagnosticToolPin Dump { get; } = new("dotnet-dump", "9.0.661903");
    internal static ImmutableArray<ExecutorDiagnosticToolPin> All { get; } = [Stack, Dump];
}
