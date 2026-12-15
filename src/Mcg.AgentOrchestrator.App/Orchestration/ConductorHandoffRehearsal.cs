using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorHandoffRehearsal(
    IConductorSupervisorProcessHost? processHost = null,
    string? dotnetPath = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
{
    private readonly IConductorSupervisorProcessHost _processHost = processHost ?? new SystemConductorSupervisorProcessHost();

    internal void Run(string successorDll, string commit, string backupDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        backupDirectory = Path.GetFullPath(backupDirectory);
        var binding = Bind(backupDirectory, timeProvider);
        Exception? primary = null;
        try
        {
            var logsDirectory = Directory.CreateDirectory(Path.Combine(backupDirectory, "rehearsal", "logs")).FullName;
            string[] commandPrefix =
                [dotnetPath ?? Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DOTNET_PATH") ?? "dotnet", Path.GetFullPath(successorDll)];

            RunStage("setup", ["conductor", "setup", .. binding.SetupArguments], logsDirectory, commandPrefix);
            RunStage("self-check", [ConductorSuccessorSelfCheck.SubcommandName, binding.ScratchRoot, binding.StateStorePath,
                commit, Path.Combine(backupDirectory, "agents.json"), Path.Combine(backupDirectory, "workers.json"),
                Path.Combine(backupDirectory, "model-functions.json")], logsDirectory, commandPrefix);
        }
        catch (Exception ex)
        {
            primary = ex;
            throw;
        }
        finally
        {
            if (TryRemoveTempDirectory(binding.TempDirectory) is { } cleanup)
            {
                var detail = $"temp={binding.TempDirectory} {cleanup.Message}";
                if (primary is null)
                    throw new InvalidOperationException($"stage=cleanup {detail}", cleanup);

                primary.Data["rehearsal-temp-cleanup"] = cleanup;
                if (primary is not OperationCanceledException)
                    throw new InvalidOperationException($"{primary.Message} cleanup=failed {detail}", primary);
            }
        }

        void RunStage(string stage, IReadOnlyList<string> arguments, string logsDirectory, IReadOnlyList<string> commandPrefix)
        {
            token.ThrowIfCancellationRequested();
            var prefix = Path.Combine(logsDirectory, stage);
            // These one-shot commands report completion through the observed process exit and streams.
            var request = new ConductorSupervisorProcessRequest(arguments, binding.ScratchRoot,
                prefix + ".json", prefix + ".out.log", prefix + ".err.log", commandPrefix,
                AdditionalEnvironment: binding.Environment);
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            ConductorSupervisorProcessResult result;
            try
            {
                result = _processHost.RunAsync(request, linked.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"stage={stage} {ex.Message} {ReadOutput(request)}", ex);
            }

            token.ThrowIfCancellationRequested();
            if (result is not { ExitCode: 0, ExitCodeObserved: true, TerminationConfirmed: true, ForcedStop: false })
                throw new InvalidOperationException($"stage={stage} exit={result.ExitCode} exitObserved={result.ExitCodeObserved} " +
                    $"terminationConfirmed={result.TerminationConfirmed} forcedStop={result.ForcedStop} {ReadOutput(request)}");
        }
    }

    // A successful call transfers ownership of TempDirectory to the caller.
    internal static (IReadOnlyList<string> SetupArguments, IReadOnlyDictionary<string, string> Environment,
        string ScratchRoot, string StateStorePath, string TempDirectory) Bind(string backupDirectory, TimeProvider? timeProvider = null)
    {
        var rehearsalDirectory = Path.Combine(backupDirectory, "rehearsal");
        var scratch = Path.Combine(rehearsalDirectory, "repo");
        var config = Directory.CreateDirectory(Path.Combine(scratch, "config")).FullName;
        File.WriteAllText(Path.Combine(config, "acceptance-manifest.json"), """
            {
              "checks": [{ "name": "handoff-rehearsal", "type": "no-op" }],
              "engine": {
                "infrastructureTestLanes": [{ "name": "handoff-rehearsal", "filter": "FullyQualifiedName~ConductorHandoffRehearsal" }]
              }
            }
            """);

        // The registry resolves a relocated default state directory relative to its data root.
        var registry = new OrchestratorProjectRegistry(Path.Combine(rehearsalDirectory, "registry"),
            Path.GetDirectoryName(backupDirectory)!);
        registry.RecordDefaultStateLocation(new(scratch, Path.GetFileName(backupDirectory),
            ".orchestrator.backup-rehearsal", (timeProvider ?? TimeProvider.System).GetUtcNow()));

        const string project = OrchestratorWorkspace.DefaultProjectName;
        const string tenant = OrchestratorWorkspace.DefaultTenantName;
        var temp = Path.GetFullPath(Path.Combine(OrchestratorTempRoot.GetRoot(), "rh-" + Guid.NewGuid().ToString("N")));
        string[] setupArguments = [$"--project={project}", $"--tenant={tenant}", "--repository-root", scratch,
            "--expected-state-directory", backupDirectory, "--disposable-fixture"];
        var environment = new Dictionary<string, string>
        {
            [OrchestratorWorkspace.RepoRootEnvironmentVariable] = scratch,
            [OrchestratorHome.EnvironmentVariable] = scratch,
            [OrchestratorProjectRegistry.RegistryHomeEnvironmentVariable] = registry.RegistryDirectory,
            [OrchestratorDataRoot.EnvironmentVariable] = registry.DataRootDirectory,
            [OrchestratorProjectSelection.ProjectEnvironmentVariable] = project,
            [OrchestratorTenantSelection.TenantEnvironmentVariable] = tenant,
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["TMPDIR"] = temp
        };
        var stateStorePath = Path.Combine(backupDirectory, "state.db");
        try
        {
            Directory.CreateDirectory(temp);
            return (setupArguments, environment, scratch, stateStorePath, temp);
        }
        catch (Exception ex)
        {
            if (TryRemoveTempDirectory(temp) is { } cleanup)
                ex.Data["rehearsal-temp-cleanup"] = cleanup;
            throw;
        }
    }

    private static Exception? TryRemoveTempDirectory(string path)
    {
        try
        {
            RecursiveDirectoryRemoval.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex)
        {
            return ex;
        }

        return null;
    }

    private static string ReadOutput(ConductorSupervisorProcessRequest request) =>
        $"{ReadLog(request.StderrPath)} {ReadLog(request.StdoutPath)}".Trim();

    private static string ReadLog(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
}
