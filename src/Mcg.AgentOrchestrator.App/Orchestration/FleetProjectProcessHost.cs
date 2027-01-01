using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FleetProjectProcessHost(
    Func<IReadOnlyList<OrchestratorProject>> listProjects,
    Func<ConductorSupervisorProcessRequest, ProcessStartInfo>? startInfoFactory = null,
    Func<string, IReadOnlyList<AcceptanceHolderLeaseRecord>>? readGateHolders = null,
    Func<string, IReadOnlyList<SpawnRegistryEntry>>? readActiveWorkers = null)
    : IConductorSupervisorProcessHost
{
    public Task<ConductorSupervisorProcessResult> RunAsync(
        ConductorSupervisorProcessRequest request, CancellationToken token)
    {
        var matches = listProjects().Where(candidate =>
            DefaultProjectStateLocation.SameRoot(candidate.RootDirectory, request.WorkingDirectory)).ToArray();
        if (matches.Length == 0)
            return new SystemConductorSupervisorProcessHost(startInfoFactory).RunAsync(request, token);

        var project = matches.Length == 1 ? matches[0] : ResolveSharedRoot(matches, request);
        var workspace = project.ResolveWorkspace();
        // Each child owns its source closures. Registrations can change until cancellation.
        var host = new SystemConductorSupervisorProcessHost(startInfoFactory,
            liveGateHolders: () => readGateHolders?.Invoke(workspace.OrchestratorDirectory)
                ?? AcceptanceHolderLease.LiveHolders(workspace.OrchestratorDirectory),
            activeWorkers: () => readActiveWorkers?.Invoke(workspace.SqliteStatePath)
                ?? new SpawnRegistry(workspace.SqliteStatePath).ListActive());
        return host.RunAsync(request, token);
    }

    private static OrchestratorProject ResolveSharedRoot(
        OrchestratorProject[] matches, ConductorSupervisorProcessRequest request)
    {
        const string prefix = "--project=";
        var argument = request.Arguments.SingleOrDefault(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return matches.SingleOrDefault(project =>
            project.Name.Equals(argument?[prefix.Length..], StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Multiple projects share '{request.WorkingDirectory}'. Specify a matching --project=<name>.");
    }
}
